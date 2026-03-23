using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace IoHelperChallenge;

/// <summary>
/// Scans a directory for files updated after a timestamp and persists scan data.
/// </summary>
public sealed class IOHelper
{
    private const string DefaultStateFileLocation = @"Data\iohelper-state.json";

    // just for new directories we havnt scanned before, look back 24 hours...
    private static readonly TimeSpan InitialLookbackWindow = TimeSpan.FromHours(24);

    // important settings, ignore inaccessible files, case matching, ignore subfolders and hidden folders
    private static readonly EnumerationOptions EnumerationOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
        MatchType = MatchType.Simple,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false
    };

    // put a lock on our state file
    private static readonly SemaphoreSlim StateFileLock = new(1, 1);

    private readonly ILogger<IOHelper> _logger;
    private readonly string _stateFilePath;

    /// <summary>
    /// Initializes a new instance of the <see cref="IOHelper"/> class.
    /// </summary>
    /// <param name="logger">The logger supplied by the consumer.</param>
    /// <param name="stateFilePath">Optional path to the JSON state file.</param>
    public IOHelper(ILogger<IOHelper> logger, string? stateFilePath = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _stateFilePath = ResolveStateFilePath(stateFilePath);
    }

    /// <summary>
    /// Gets the latest updated file write time observed by the most recent scan, expressed in local time.
    /// </summary>
    public DateTime latestFileWriteTime { get; private set; } = DateTime.MinValue;

    /// <summary>
    /// Scans the supplied directory and returns files matching the pattern whose creation time or write time is newer than the effective cutoff.
    /// </summary>
    /// <param name="sourceFolderPath">The directory to scan.</param>
    /// <param name="searchPattern">A simple search pattern such as <c>*.txt</c>.</param>
    /// <param name="lastExecutionTimestamp">Optional override for the last execution timestamp.</param>
    /// <param name="cancellationToken">A cancellation token for interrupting long-running scans.</param>
    /// <returns>A list of full file paths that were created or updated after the effective cutoff timestamp.</returns>
    public async Task<List<string>> GetNewOrUpdatedFiles(
        string sourceFolderPath,
        string searchPattern,
        DateTime? lastExecutionTimestamp = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFolderPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(searchPattern);

        string normalizedSourceFolder = Path.GetFullPath(sourceFolderPath.Trim());
        if (!IsSupportedSearchPattern(searchPattern))
        {
            _logger.LogError("Invalid search pattern '{SearchPattern}'. Patterns must target file names only.", searchPattern);
            latestFileWriteTime = DateTime.MinValue;
            return [];
        }

        if (!Directory.Exists(normalizedSourceFolder))
        {
            _logger.LogWarning("Directory '{SourceFolder}' does not exist. Returning an empty result set.", normalizedSourceFolder);
            latestFileWriteTime = DateTime.MinValue;
            return [];
        }

        DateTime effectiveCutoffUtc = lastExecutionTimestamp?.ToUniversalTime()
            ?? await GetStoredCutoffUtcOrLookbackAsync(normalizedSourceFolder, searchPattern, cancellationToken).ConfigureAwait(false);

        DateTime scanStartedUtc = DateTime.UtcNow;
        List<string> updatedFiles = [];
        long processedFiles = 0;
        long errors = 0;
        DateTime? latestMatchedWriteTimeUtc = null;

        _logger.LogInformation(
            "Scan started. Directory='{SourceFolder}', Pattern='{SearchPattern}', CutoffUtc='{CutoffUtc:O}', StateFile='{StateFilePath}'.",
            normalizedSourceFolder,
            searchPattern,
            effectiveCutoffUtc,
            _stateFilePath);

        try
        {
            using UpdatedFileCandidateEnumerator enumerator = new(
                normalizedSourceFolder,
                searchPattern,
                EnumerationOptions,
                ex =>
                {
                    Interlocked.Increment(ref errors);
                    _logger.LogError(ex, "Enumeration error under '{SourceFolder}'.", normalizedSourceFolder);
                });

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                bool hasNext;
                try
                {
                    hasNext = enumerator.MoveNext();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                {
                    errors++;
                    _logger.LogError(ex, "Scanning terminated early for '{SourceFolder}'.", normalizedSourceFolder);
                    break;
                }

                if (!hasNext)
                {
                    break;
                }

                // this is a record for memory optimization
                UpdatedFileCandidate candidate = enumerator.Current;
                processedFiles++;

                if (candidate.LastWriteTimeUtc <= effectiveCutoffUtc && candidate.CreationTimeUtc <= effectiveCutoffUtc)
                {
                    continue;
                }

                updatedFiles.Add(candidate.FullPath);

                if (!latestMatchedWriteTimeUtc.HasValue || candidate.LastWriteTimeUtc > latestMatchedWriteTimeUtc.Value)
                {
                    latestMatchedWriteTimeUtc = candidate.LastWriteTimeUtc;
                }
            }

            errors += enumerator.ErrorCount;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "Scan canceled. Directory='{SourceFolder}', Pattern='{SearchPattern}', ProcessedFiles={ProcessedFiles}, UpdatedFiles={UpdatedFiles}.",
                normalizedSourceFolder,
                searchPattern,
                processedFiles,
                updatedFiles.Count);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException or ArgumentException)
        {
            errors++;
            _logger.LogError(ex, "Scan failed for '{SourceFolder}'.", normalizedSourceFolder);
        }

        latestFileWriteTime = (latestMatchedWriteTimeUtc ?? effectiveCutoffUtc).ToLocalTime();

        DateTime nextResumeUtc = latestMatchedWriteTimeUtc.HasValue && latestMatchedWriteTimeUtc.Value > scanStartedUtc
            ? latestMatchedWriteTimeUtc.Value
            : scanStartedUtc;

        await PersistScanStateAsync(
            normalizedSourceFolder,
            searchPattern,
            nextResumeUtc,
            latestMatchedWriteTimeUtc,
            scanStartedUtc,
            cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Scan completed. Directory='{SourceFolder}', Pattern='{SearchPattern}', ProcessedFiles={ProcessedFiles}, UpdatedFiles={UpdatedFiles}, Errors={Errors}, LatestWriteUtc='{LatestWriteUtc}'.",
            normalizedSourceFolder,
            searchPattern,
            processedFiles,
            updatedFiles.Count,
            errors,
            latestMatchedWriteTimeUtc?.ToString("O") ?? "n/a");

        return updatedFiles;
    }

    private static bool IsSupportedSearchPattern(string searchPattern)
    {
        return searchPattern.IndexOf(Path.DirectorySeparatorChar) < 0
            && searchPattern.IndexOf(Path.AltDirectorySeparatorChar) < 0;
    }

    private static string ResolveStateFilePath(string? stateFilePath)
    {
        if (!string.IsNullOrWhiteSpace(stateFilePath))
        {
            return Path.GetFullPath(stateFilePath);
        }

        string bundledPath = Path.IsPathRooted(DefaultStateFileLocation)
            ? DefaultStateFileLocation
            : Path.Combine(AppContext.BaseDirectory, DefaultStateFileLocation);

        if (CanOpenStatePath(bundledPath))
        {
            return bundledPath;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IoHelperChallenge",
            "iohelper-state.json");
    }

    private static bool CanOpenStatePath(string stateFilePath)
    {
        try
        {
            string? directory = Path.GetDirectoryName(stateFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using FileStream stream = new(stateFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<DateTime> GetStoredCutoffUtcOrLookbackAsync(
        string sourceFolderPath,
        string searchPattern,
        CancellationToken cancellationToken)
    {
        ScanStateFile stateFile = await LoadStateFileAsync(cancellationToken).ConfigureAwait(false);
        ScanStateEntry? existingEntry = stateFile.Scans.FirstOrDefault(entry =>
            string.Equals(entry.SourceFolderPath, sourceFolderPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(entry.SearchPattern, searchPattern, StringComparison.OrdinalIgnoreCase));

        if (existingEntry is not null)
        {
            return DateTime.SpecifyKind(existingEntry.ResumeFromUtc, DateTimeKind.Utc);
        }

        return DateTime.UtcNow - InitialLookbackWindow;
    }

    private async Task PersistScanStateAsync(
        string sourceFolderPath,
        string searchPattern,
        DateTime resumeFromUtc,
        DateTime? latestObservedWriteTimeUtc,
        DateTime lastScanStartedUtc,
        CancellationToken cancellationToken)
    {
        try
        {
            ScanStateFile stateFile = await LoadStateFileAsync(cancellationToken).ConfigureAwait(false);
            ScanStateEntry? existingEntry = stateFile.Scans.FirstOrDefault(entry =>
                string.Equals(entry.SourceFolderPath, sourceFolderPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.SearchPattern, searchPattern, StringComparison.OrdinalIgnoreCase));

            if (existingEntry is null)
            {
                stateFile.Scans.Add(new ScanStateEntry
                {
                    SourceFolderPath = sourceFolderPath,
                    SearchPattern = searchPattern,
                    ResumeFromUtc = DateTime.SpecifyKind(resumeFromUtc, DateTimeKind.Utc),
                    LatestObservedWriteTimeUtc = latestObservedWriteTimeUtc.HasValue
                        ? DateTime.SpecifyKind(latestObservedWriteTimeUtc.Value, DateTimeKind.Utc)
                        : null,
                    LastScanStartedUtc = DateTime.SpecifyKind(lastScanStartedUtc, DateTimeKind.Utc),
                    LastUpdatedUtc = DateTime.UtcNow
                });
            }
            else
            {
                existingEntry.ResumeFromUtc = DateTime.SpecifyKind(resumeFromUtc, DateTimeKind.Utc);
                existingEntry.LatestObservedWriteTimeUtc = latestObservedWriteTimeUtc.HasValue
                    ? DateTime.SpecifyKind(latestObservedWriteTimeUtc.Value, DateTimeKind.Utc)
                    : null;
                existingEntry.LastScanStartedUtc = DateTime.SpecifyKind(lastScanStartedUtc, DateTimeKind.Utc);
                existingEntry.LastUpdatedUtc = DateTime.UtcNow;
            }

            await SaveStateFileAsync(stateFile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(ex, "Failed to persist state to '{StateFilePath}'.", _stateFilePath);
        }
    }

    private async Task<ScanStateFile> LoadStateFileAsync(CancellationToken cancellationToken)
    {
        await StateFileLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            string? directory = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (!File.Exists(_stateFilePath))
            {
                ScanStateFile emptyState = new();
                await SaveStateFileCoreAsync(emptyState, cancellationToken).ConfigureAwait(false);
                return emptyState;
            }

            await using FileStream stream = new(
                _stateFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 16 * 1024,
                useAsync: true);

            if (stream.Length == 0)
            {
                return new ScanStateFile();
            }

            ScanStateFile? state = await JsonSerializer.DeserializeAsync<ScanStateFile>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return state ?? new ScanStateFile();
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "State file '{StateFilePath}' contained invalid JSON. Reinitializing it.", _stateFilePath);
            return new ScanStateFile();
        }
        finally
        {
            StateFileLock.Release();
        }
    }

    private async Task SaveStateFileAsync(ScanStateFile stateFile, CancellationToken cancellationToken)
    {
        await StateFileLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await SaveStateFileCoreAsync(stateFile, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            StateFileLock.Release();
        }
    }

    private async Task SaveStateFileCoreAsync(ScanStateFile stateFile, CancellationToken cancellationToken)
    {
        string? directory = Path.GetDirectoryName(_stateFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await using FileStream stream = new(
            _stateFilePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 16 * 1024,
            useAsync: true);

        await JsonSerializer.SerializeAsync(stream, stateFile, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Subclass for FilesystemEnumerator to: track errors, transform file entries to our internal class, and filter by our search pattern.
    /// </summary>
    private sealed class UpdatedFileCandidateEnumerator : FileSystemEnumerator<UpdatedFileCandidate>
    {
        private readonly Action<Exception> _onError;
        private readonly string _searchPattern;

        public UpdatedFileCandidateEnumerator(
            string directory,
            string searchPattern,
            EnumerationOptions options,
            Action<Exception> onError)
            : base(directory, options)
        {
            _searchPattern = searchPattern;
            _onError = onError;
        }

        public long ErrorCount { get; private set; }

        protected override bool ContinueOnError(int error)
        {
            ErrorCount++;
            _onError(CreateIOException(error));
            return true;
        }

        protected override UpdatedFileCandidate TransformEntry(ref FileSystemEntry entry)
        {
            return new UpdatedFileCandidate(
                entry.ToFullPath(),
                entry.CreationTimeUtc.UtcDateTime,
                entry.LastWriteTimeUtc.UtcDateTime);
        }

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            return !entry.IsDirectory
                && FileSystemName.MatchesSimpleExpression(_searchPattern, entry.FileName, ignoreCase: true);
        }

        private static IOException CreateIOException(int error)
        {
            string message = new System.ComponentModel.Win32Exception(error).Message;
            return new IOException(message, Marshal.GetExceptionForHR(error));
        }
    }

    // importantly, this is a record for performance purposes
    private sealed record UpdatedFileCandidate(string FullPath, DateTime CreationTimeUtc, DateTime LastWriteTimeUtc);
}

internal sealed class ScanStateFile
{
    public List<ScanStateEntry> Scans { get; init; } = [];
}

internal sealed class ScanStateEntry
{
    public string SourceFolderPath { get; init; } = string.Empty;

    public string SearchPattern { get; init; } = string.Empty;

    public DateTime ResumeFromUtc { get; set; }

    public DateTime? LatestObservedWriteTimeUtc { get; set; }

    public DateTime LastScanStartedUtc { get; set; }

    public DateTime LastUpdatedUtc { get; set; }
}

using System.Security.Cryptography;

namespace IoHelperChallenge;

/// <summary>
/// Generates large volumes of test files for exercising the IOHelper scan path.
/// </summary>
public static class TestFileGenerator
{
    private const int MinFileSizeBytes = 1 * 1024;
    private const int MaxFileSizeBytes = 20 * 1024;

    private static readonly string[] Extensions =
    [
        ".txt",
        ".csv",
        ".xls",
        ".json",
        ".log",
        ".dat"
    ];

    /// <summary>
    /// Creates random test files in a target directory.
    /// </summary>
    /// <param name="fileCount">The number of files to create.</param>
    /// <param name="targetDirectory">An optional target directory. Defaults to a timestamped temp folder.</param>
    /// <param name="cancellationToken">A cancellation token used to stop generation.</param>
    /// <returns>The directory that received the generated files.</returns>
    public static async Task<string> GenerateRandomFilesAsync(
        int fileCount,
        string? targetDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (fileCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fileCount), "File count cannot be negative.");
        }

        string outputDirectory = targetDirectory ?? Path.Combine(
            Path.GetTempPath(),
            $"IoHelperChallenge-{DateTime.UtcNow:yyyyMMddHHmmss}");

        Directory.CreateDirectory(outputDirectory);

        byte[] randomBytes = new byte[8 * 1024];
        for (int index = 0; index < fileCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string extension = Extensions[Random.Shared.Next(Extensions.Length)];
            string filePath = Path.Combine(outputDirectory, $"{Guid.NewGuid():N}{extension}");
            int targetCharacterCount = Random.Shared.Next(MinFileSizeBytes, MaxFileSizeBytes + 1);

            await using FileStream stream = new(
                filePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                useAsync: true);

            await using StreamWriter writer = new(stream);

            int charactersWritten = 0;
            while (charactersWritten < targetCharacterCount)
            {
                cancellationToken.ThrowIfCancellationRequested();

                RandomNumberGenerator.Fill(randomBytes);
                string base64Chunk = Convert.ToBase64String(randomBytes);

                int charactersToWrite = Math.Min(base64Chunk.Length, targetCharacterCount - charactersWritten);
                await writer.WriteAsync(base64Chunk.AsMemory(0, charactersToWrite), cancellationToken).ConfigureAwait(false);
                charactersWritten += charactersToWrite;
            }
        }

        return outputDirectory;
    }
}

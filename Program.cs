using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IoHelperChallenge;

public static class Program
{
    public static async Task Main(string[] args)
    {
        using ServiceProvider serviceProvider = CreateServiceProvider();
        IOHelper iOHelper = serviceProvider.GetRequiredService<IOHelper>();
        ScanContext currentContext = await ResolveInitialContextAsync(args);

        Console.WriteLine("IOHelper interactive console");
        Console.WriteLine("Type 'help' for commands, or 'exit' to close the app.");
        Console.WriteLine();

        //await RunScanAsync(iOHelper, currentContext.SourceFolder, currentContext.SearchPattern);

        while (true)
        {
            Console.WriteLine();
            Console.Write("iohelper> ");

            string? input = Console.ReadLine();
            if (input is null)
            {
                return;
            }

            string[] commandParts = TokenizeCommand(input);
            if (commandParts.Length == 0)
            {
                continue;
            }

            string command = commandParts[0].ToLowerInvariant();
            switch (command)
            {
                case "help":
                    PrintHelp();
                    break;

                case "status":
                    Console.WriteLine($"Current folder: {currentContext.SourceFolder}");
                    Console.WriteLine($"Current pattern: {currentContext.SearchPattern}");
                    Console.WriteLine($"Latest file write time: {iOHelper.latestFileWriteTime:O}");
                    break;

                case "scan":
                    if (commandParts.Length == 1)
                    {
                        await RunScanAsync(iOHelper, currentContext.SourceFolder, currentContext.SearchPattern);
                        break;
                    }

                    if (commandParts.Length is not 3 and not 4)
                    {
                        Console.WriteLine("Usage: scan");
                        Console.WriteLine("Usage: scan \"<folder>\" \"<pattern>\"");
                        Console.WriteLine("Usage: scan \"<folder>\" \"<pattern>\" \"<timestamp>\"");
                        break;
                    }

                    currentContext = new ScanContext(commandParts[1], commandParts[2]);
                    DateTime? since = null;
                    if (commandParts.Length == 4)
                    {
                        if (!TryParseTimestamp(commandParts[3], out DateTime parsedTimestamp))
                        {
                            Console.WriteLine("Could not parse the timestamp. Try an ISO value like 2026-03-22T17:00:00.");
                            break;
                        }

                        since = parsedTimestamp;
                    }

                    await RunScanAsync(iOHelper, currentContext.SourceFolder, currentContext.SearchPattern, since);
                    break;

                case "generate":
                    if (commandParts.Length is < 2 or > 3)
                    {
                        Console.WriteLine("Usage: generate <fileCount>");
                        Console.WriteLine("Usage: generate <fileCount> \"<targetFolder>\"");
                        break;
                    }

                    if (!int.TryParse(commandParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fileCount) || fileCount < 0)
                    {
                        Console.WriteLine("File count must be a non-negative integer.");
                        break;
                    }

                    string? targetFolder = commandParts.Length == 3 ? commandParts[2] : null;
                    string generatedFolder = await TestFileGenerator.GenerateRandomFilesAsync(fileCount, targetFolder);
                    currentContext = new ScanContext(generatedFolder, "*.txt");

                    Console.WriteLine($"Generated {fileCount:N0} files in: {generatedFolder}");
                    Console.WriteLine("Current scan context has been updated to the generated folder with pattern '*.txt'.");
                    break;

                case "exit":
                case "quit":
                    return;

                default:
                    Console.WriteLine($"Unknown command '{commandParts[0]}'. Type 'help' to see available commands.");
                    break;
            }
        }
    }

    private static async Task<ScanContext> ResolveInitialContextAsync(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("--generate", StringComparison.OrdinalIgnoreCase))
        {
            int fileCount = args.Length > 1 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCount)
                ? parsedCount
                : 1_000;

            string? targetFolder = args.Length > 2 ? args[2] : null;
            string generatedFolder = await TestFileGenerator.GenerateRandomFilesAsync(fileCount, targetFolder);
            Console.WriteLine($"Generated {fileCount:N0} files in: {generatedFolder}");
            return new ScanContext(generatedFolder, "*.txt");
        }

        if (args.Length >= 2)
        {
            return new ScanContext(args[0], args[1]);
        }

        string sourceFolder = Path.Combine(Path.GetTempPath(), "IoHelperChallengeDemo");
        if (!Directory.Exists(sourceFolder) || !Directory.EnumerateFileSystemEntries(sourceFolder).Any())
        {
            sourceFolder = await TestFileGenerator.GenerateRandomFilesAsync(250, sourceFolder);
        }

        Console.WriteLine($"Using demo folder: {sourceFolder}");
        return new ScanContext(sourceFolder, "*.txt");
    }

    private static async Task RunScanAsync(
        IOHelper iOHelper,
        string sourceFolder,
        string searchPattern,
        DateTime? lastExecutionTimestamp = null)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();

        List<string> listOfFiles = await iOHelper.GetNewOrUpdatedFiles(sourceFolder, searchPattern, lastExecutionTimestamp);

        stopwatch.Stop();
        Console.WriteLine($"Number of files: {listOfFiles.Count}");
        Console.WriteLine($"Latest file write time: {iOHelper.latestFileWriteTime:O}");
        Console.WriteLine($"Time taken: {stopwatch.ElapsedMilliseconds} ms");

        if (listOfFiles.Count > 0)
        {
            Console.WriteLine($"First matching file: {listOfFiles[0]}");
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Available commands:");
        Console.WriteLine("  scan");
        Console.WriteLine("    Re-runs the scan using the current folder and pattern.");
        Console.WriteLine("  scan \"<folder>\" \"<pattern>\"");
        Console.WriteLine("    Updates the current folder/pattern and scans using the persisted watermark.");
        Console.WriteLine("  scan \"<folder>\" \"<pattern>\" \"<timestamp>\"");
        Console.WriteLine("    Runs a scan using an explicit timestamp instead of the stored watermark.");
        Console.WriteLine("  generate <fileCount>");
        Console.WriteLine("    Creates random test files in a temp folder and sets that folder as the current scan target.");
        Console.WriteLine("  generate <fileCount> \"<targetFolder>\"");
        Console.WriteLine("    Creates random test files in the folder you provide.");
        Console.WriteLine("  status");
        Console.WriteLine("    Shows the current folder, pattern, and latest file write time.");
        Console.WriteLine("  help");
        Console.WriteLine("    Shows this command list.");
        Console.WriteLine("  exit");
        Console.WriteLine("    Closes the application.");
    }

    private static string[] TokenizeCommand(string input)
    {
        List<string> tokens = [];
        StringBuilder current = new();
        bool inQuotes = false;

        foreach (char character in input)
        {
            if (character == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(character) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(character);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return [.. tokens];
    }

    private static bool TryParseTimestamp(string value, out DateTime timestamp)
    {
        return DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal,
            out timestamp);
    }

    private static ServiceProvider CreateServiceProvider()
    {
        ServiceCollection services = new();

        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
            });
            builder.SetMinimumLevel(LogLevel.Information);
        });

        services.AddSingleton<IOHelper>();

        return services.BuildServiceProvider();
    }

    private sealed record ScanContext(string SourceFolder, string SearchPattern);
}

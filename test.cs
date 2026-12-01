using System.Text.Json;

const string inputPath = "input.txt";
const string outputPath = "results.jsonl";
const int maxParallelism = 20;

using var cts = new CancellationTokenSource();

Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    cts.Cancel();
};

// Load already processed parameters
var seen = new HashSet<string>(StringComparer.Ordinal);

if (File.Exists(outputPath))
{
    foreach (var line in File.ReadLines(outputPath))
    {
        if (string.IsNullOrWhiteSpace(line))
            continue;

        try
        {
            var result = JsonSerializer.Deserialize<Result>(line);

            if (result?.Parameter is not null &&
                result.Response is not null)
            {
                seen.Add(result.Parameter);
            }
        }
        catch (JsonException)
        {
            Console.Error.WriteLine("Skipping invalid result line.");
        }
    }
}

Console.WriteLine($"Previously processed: {seen.Count}");

// Filter completed parameters and input duplicates
var pending = File.ReadLines(inputPath)
    .Where(p => !string.IsNullOrWhiteSpace(p))
    .Where(seen.Add)
    .ToList();

Console.WriteLine($"Remaining: {pending.Count}");

using var httpClient = new HttpClient
{
    Timeout = TimeSpan.FromSeconds(30)
};

using var writeLock = new SemaphoreSlim(1, 1);

// Open the result file and position at the end
await using var stream = new FileStream(
    outputPath,
    FileMode.OpenOrCreate,
    FileAccess.ReadWrite,
    FileShare.Read);

// Isolate any incomplete line from an interrupted execution
if (stream.Length > 0)
{
    stream.Seek(-1, SeekOrigin.End);

    if (stream.ReadByte() != '\n')
        stream.WriteByte((byte)'\n');
}

await using var writer = new StreamWriter(stream)
{
    AutoFlush = true
};

var processed = 0;

try
{
    await Parallel.ForEachAsync(
        pending,
        new ParallelOptions
        {
            MaxDegreeOfParallelism = maxParallelism,
            CancellationToken = cts.Token
        },
        async (parameter, token) =>
        {
            string response;

            try
            {
                var url = "https://api.example.com/resource"
                    + $"?parameter={Uri.EscapeDataString(parameter)}";

                response = await httpClient.GetStringAsync(url, token);
            }
            catch (HttpRequestException ex)
            {
                Console.Error.WriteLine(
                    $"Failed: {parameter} - {ex.Message}");

                return;
            }
            catch (OperationCanceledException)
                when (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Timeout: {parameter}");
                return;
            }

            var result = JsonSerializer.Serialize(
                new Result(parameter, response));

            // Only one worker can write at a time
            await writeLock.WaitAsync();

            try
            {
                await writer.WriteLineAsync(result);
            }
            finally
            {
                writeLock.Release();
            }

            var count = Interlocked.Increment(ref processed);

            if (count % 100 == 0)
            {
                Console.WriteLine(
                    $"Processed: {count}/{pending.Count}");
            }
        });
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    Console.WriteLine("Execution cancelled.");
}

Console.WriteLine($"Successfully processed: {processed}");

public sealed record Result(string Parameter, string Response);

static void RemoveIncompleteLastLine(string path)
{
    if (!File.Exists(path))
        return;

    using var stream = new FileStream(
        path,
        FileMode.Open,
        FileAccess.ReadWrite,
        FileShare.None);

    for (long position = stream.Length - 1; position >= 0; position--)
    {
        stream.Position = position;

        if (stream.ReadByte() == '\n')
        {
            stream.SetLength(position + 1);
            return;
        }
    }

    // No complete line found
    stream.SetLength(0);
}
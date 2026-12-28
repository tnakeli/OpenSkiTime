using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenSkiTime.AiControl;
using static OpenSkiTime.AiControl.CommandArguments;

namespace OpenSkiTime.Cli;

internal static class Program
{
    private static readonly ControlJson s_pretty = new(new JsonSerializerOptions(ControlJson.Default.Options) { WriteIndented = true });

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        var json = args.Contains("--json", StringComparer.Ordinal) ? ControlJson.Default : s_pretty;
        try
        {
            return await RunAsync(args, json, stop.Token);
        }
        catch (ControlException ex)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new ControlError(ex.Code, ex.Message), json.ControlError));
            return ControlErrors.ExitCode(ex.Code);
        }
        catch (OperationCanceledException) { return 130; }
    }

    private static async Task<int> RunAsync(string[] args, ControlJson json, CancellationToken ct)
    {
        var words = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var word = args[i];
            if (word == "--json") { continue; }
            if (word is "--help" or "-h") { words.Insert(0, "help"); continue; }
            if (!word.StartsWith("--", StringComparison.Ordinal)) { words.Add(word); continue; }
            if (++i == args.Length || !options.TryAdd(word[2..].Replace('-', '_'), args[i]))
            { throw Invalid("Give each option once, with its value."); }
        }
        if (words.Count == 0) { words.Add("help"); }
        if (words is ["mcp"] && options.Count == 0)
        {
            await McpControl.RunAsync(ct);
            return 0;
        }
        if (words[0] is "describe" or "help")
        {
            if (options.Count != 0) { throw Invalid("Give the name of the command without options."); }
            if (words.Count > 1)
            {
                var definition = Find(words.Skip(1));
                Console.WriteLine(JsonSerializer.Serialize(definition, json.ControlCommand));
            }
            else if (words[0] == "describe")
            { Console.WriteLine(JsonSerializer.Serialize(CommandCatalogue.All.ToArray(), json.ControlCommandArray)); }
            else
            {
                Console.WriteLine("openskitime AREA VERB [--option value] [--instance ID] [--json]");
                Console.WriteLine("openskitime help [AREA VERB] | describe --json | instances | doctor [--instance ID] | mcp");
                foreach (var command in CommandCatalogue.All) { Console.WriteLine($"  {command.Name,-26} {command.Summary}"); }
            }
            return 0;
        }

        var client = new ControlClient(InstanceRecord.LocalData, "cli", "openskitime", ControlProtocol.Build);
        if (words is ["instances"] && options.Count == 0)
        {
            Console.WriteLine(JsonSerializer.Serialize(client.Instances().ToArray(), json.InstanceRecordArray));
            return 0;
        }
        Guid? instance = null;
        if (options.Remove("instance", out var id))
        { instance = Guid.TryParse(id, out var guid) && guid != Guid.Empty ? guid : throw Invalid("Invalid instance ID."); }

        if (words is ["doctor"] && options.Count == 0)
        {
            // Use the ordinary authenticated handshake and a read that works even without an event.
            // Keep race names, paths, selections and timing data out of setup logs.
            var status = await client.SendAsync(instance, new(Guid.NewGuid(), "app.status"), ct);
            if (status.Error is { } problem) { throw new ControlException(problem.Code, problem.Message); }
            if (status.Result is not { ValueKind: JsonValueKind.Object } result ||
                !result.TryGetProperty("instance", out var target) || target.ValueKind != JsonValueKind.String ||
                !target.TryGetGuid(out var selected) || selected == Guid.Empty || instance is not null && selected != instance ||
                !result.TryGetProperty("access", out var permission) || permission.ValueKind != JsonValueKind.String ||
                permission.GetString() is not ("read" or "change"))
            { throw new ControlException(ControlErrors.Failed, "The application did not confirm control access."); }
            var report = new JsonObject
            {
                ["instance"] = selected, ["version"] = ControlProtocol.Build,
                ["protocol"] = ControlProtocol.Version, ["access"] = permission.GetString()
            };
            Console.WriteLine(JsonSerializer.Serialize(report.Deserialize(json.JsonElement), json.JsonElement));
            return 0;
        }

        var entry = Find(words);
        var values = FromOptions(entry, options);
        var parsed = new CommandArguments(entry, values);
        var reply = await client.SendAsync(instance, new(parsed.RequestId, entry.Name, values), ct);
        Console.WriteLine(JsonSerializer.Serialize(reply, json.ControlReply));
        return reply.Error is { } error ? ControlErrors.ExitCode(error.Code) : 0;
    }

    private static ControlCommand Find(IEnumerable<string> words) =>
        CommandCatalogue.Find(string.Join('.', words)) ?? throw Invalid("Unknown command. Run openskitime help.");
}

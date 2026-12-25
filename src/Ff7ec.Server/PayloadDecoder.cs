using System.Text;
using System.Text.Json;
using System.Web;

namespace Ff7ec.Server;

/// <summary>
/// Offline command-line decoder for captured or gap-logged API bodies. Decrypts and
/// decompresses a .body.bin file, then prints its protobuf fields as an indented tree so
/// that new endpoints can be mapped without the original .proto definitions.
///
/// Usage: Ff7ec.Server decode &lt;file.body.bin | file.meta.json | file.request.json&gt;
///            [--key auto|client|server] [--user-id N] [--no-redact] [--max-depth N]
///            [--max-bytes N]
/// </summary>
internal static class PayloadDecoder
{
    private const string Usage =
        """
        Usage: dotnet run --project src/Ff7ec.Server -- decode <file> [options]

          <file>             A .body.bin, or its .meta.json (captured response) or
                             .request.json (gap request) sibling.

        Options:
          --key auto|client|server
                             Which API key to decrypt with (default: auto). Requests
                             sent by the game use the client key; responses use the server key.
          --user-id N        Account user ID to redact. Read automatically from the
                             sibling .meta.json/.request.json when present.
          --no-redact        Print the user ID instead of <user_id>.
          --max-depth N      Stop expanding nested messages below depth N (default 24).
          --max-bytes N      Hex bytes shown for opaque values (default 48).
        """;

    private static readonly Dictionary<int, string> RootNames = new()
    {
        [101] = "CommonResponse",
    };

    private static readonly Dictionary<int, string> TableNames = new()
    {
        [17062056] = "UserPartyMember",
        [78231314] = "UserStoryDramaSelection",
        [242346576] = "UserHomeBackgroundSetting",
        [312005933] = "UserParty",
    };

    private sealed record Options(int MaxDepth, int MaxBytes, string? UserId, bool Redact);

    private sealed record Field(int Number, int WireType, ulong Scalar, byte[] Bytes);

    public static int Run(string[] args)
    {
        string? file = null;
        var key = "auto";
        string? userId = null;
        var redact = true;
        var maxDepth = 24;
        var maxBytes = 48;

        for (var i = 0; i < args.Length; i++)
        {
            string NextValue() => i + 1 < args.Length
                ? args[++i]
                : throw new ArgumentException($"{args[i]} needs a value.");
            try
            {
                switch (args[i])
                {
                    case "--key": key = NextValue().ToLowerInvariant(); break;
                    case "--user-id": userId = NextValue(); break;
                    case "--no-redact": redact = false; break;
                    case "--max-depth": maxDepth = int.Parse(NextValue()); break;
                    case "--max-bytes": maxBytes = int.Parse(NextValue()); break;
                    case "-h" or "--help": Console.WriteLine(Usage); return 0;
                    default:
                        if (args[i].StartsWith("--") || file is not null)
                            throw new ArgumentException($"Unexpected argument '{args[i]}'.");
                        file = args[i];
                        break;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine(Usage);
                return 2;
            }
        }

        if (file is null || key is not ("auto" or "client" or "server"))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var basePath = StripSuffix(file, ".body.bin", ".meta.json", ".request.json");
        var bodyPath = basePath + ".body.bin";
        if (!File.Exists(bodyPath))
        {
            Console.Error.WriteLine($"Body file not found: {bodyPath}");
            return 1;
        }

        var (metaLabel, metaPathAndQuery, metaKind) = ReadSiblingMeta(basePath);
        userId ??= GetUserId(metaPathAndQuery);
        if (key == "auto" && metaKind is not null) key = metaKind;

        var body = File.ReadAllBytes(bodyPath);
        var candidates = key switch
        {
            "client" => new[] { ("client", SecurePayload.ClientApiKey) },
            "server" => new[] { ("server", SecurePayload.ServerApiKey) },
            _ => new[] { ("server", SecurePayload.ServerApiKey), ("client", SecurePayload.ClientApiKey) },
        };

        byte[]? plain = null;
        string? usedKey = null;
        var errors = new List<string>();
        foreach (var (name, keyBytes) in candidates)
        {
            try
            {
                var candidate = SecurePayload.Decompress(SecurePayload.Decrypt(body, keyBytes));
                if (TryParse(candidate, out _))
                {
                    plain = candidate;
                    usedKey = name;
                    break;
                }
                errors.Add($"{name} key: decrypted but not valid protobuf");
            }
            catch (Exception ex)
            {
                errors.Add($"{name} key: {ex.Message}");
            }
        }

        if (plain is null)
        {
            Console.Error.WriteLine($"Could not decode {bodyPath}:");
            foreach (var error in errors) Console.Error.WriteLine($"  {error}");
            return 1;
        }

        var options = new Options(maxDepth, maxBytes, userId, redact && userId is not null);
        var output = new StringBuilder();
        if (metaLabel is not null) output.AppendLine($"# {Redact(metaLabel, options)}");
        output.AppendLine($"# {Path.GetFileName(bodyPath)}: {body.Length} B encrypted, {plain.Length} B protobuf, {usedKey} key");
        if (userId is not null)
            output.AppendLine(options.Redact ? "# user ID values shown as <user_id>" : "# user ID redaction disabled");
        else
            output.AppendLine("# WARNING: no user ID known (pass --user-id); output is NOT redacted");

        TryParse(plain, out var root);
        WriteFields(output, root!, depth: 0, path: [], options);
        Console.Write(output.ToString());
        return 0;
    }

    private static void WriteFields(StringBuilder output, List<Field> fields, int depth, List<int> path, Options options)
    {
        var indent = new string(' ', depth * 2);
        foreach (var field in fields)
        {
            var label = GetLabel(path, field.Number);
            var name = label is null ? $"{field.Number}" : $"{field.Number} ({label})";
            switch (field.WireType)
            {
                case 0:
                    output.AppendLine($"{indent}{name}: {FormatVarint(field.Scalar, options)}");
                    break;
                case 1:
                    output.AppendLine($"{indent}{name}: fixed64 {FormatVarint(field.Scalar, options)} / double {BitConverter.Int64BitsToDouble((long)field.Scalar)}");
                    break;
                case 5:
                    output.AppendLine($"{indent}{name}: fixed32 {(uint)field.Scalar} / float {BitConverter.Int32BitsToSingle((int)field.Scalar)}");
                    break;
                case 2:
                    WriteLengthDelimited(output, field, indent, name, depth, path, options);
                    break;
            }
        }
    }

    private static void WriteLengthDelimited(
        StringBuilder output,
        Field field,
        string indent,
        string name,
        int depth,
        List<int> path,
        Options options)
    {
        var bytes = field.Bytes;
        if (bytes.Length == 0)
        {
            output.AppendLine($"{indent}{name}: <empty>");
            return;
        }

        if (TryGetText(bytes, out var text))
        {
            output.AppendLine($"{indent}{name}: \"{Redact(Escape(text), options)}\"");
            return;
        }

        if (TryParse(bytes, out var nested))
        {
            if (depth + 1 >= options.MaxDepth)
            {
                output.AppendLine($"{indent}{name}: message {bytes.Length} B (not expanded: --max-depth)");
                return;
            }
            output.AppendLine($"{indent}{name}: message {bytes.Length} B {{");
            WriteFields(output, nested!, depth + 1, [.. path, field.Number], options);
            output.AppendLine($"{indent}}}");
            return;
        }

        if (TryReadPackedVarints(bytes, out var packed))
        {
            output.AppendLine(
                $"{indent}{name}: packed varints [{string.Join(", ", packed.Select(v => FormatVarint(v, options)))}] (bytes {FormatHex(bytes, options)})");
            return;
        }

        output.AppendLine($"{indent}{name}: bytes {bytes.Length} B {FormatHex(bytes, options)}");
    }

    private static string FormatHex(byte[] bytes, Options options) =>
        Convert.ToHexString(bytes, 0, Math.Min(bytes.Length, options.MaxBytes)) +
        (bytes.Length > options.MaxBytes ? "..." : string.Empty);

    private static string? GetLabel(List<int> path, int number)
    {
        if (path.Count == 0) return RootNames.GetValueOrDefault(number);
        // CommonResponse(101).User(1).tables(1).<table>
        if (path is [101] && number == 1) return "User";
        if (path is [101, 1] && number == 1) return "tables";
        if (path is [101, 1, 1]) return TableNames.GetValueOrDefault(number);
        return null;
    }

    private static string FormatVarint(ulong value, Options options)
    {
        if (options.UserId is not null && options.Redact && value.ToString() == options.UserId)
            return "<user_id>";
        var signed = unchecked((long)value);
        return signed < 0 ? $"{value} (int64 {signed})" : value.ToString();
    }

    private static string Redact(string text, Options options) =>
        options.Redact && options.UserId is not null
            ? text.Replace(options.UserId, "<user_id>", StringComparison.Ordinal)
            : text;

    private static bool TryParse(byte[] bytes, out List<Field>? fields)
    {
        fields = new List<Field>();
        var offset = 0;
        try
        {
            while (offset < bytes.Length)
            {
                var tag = ProtobufWire.ReadVarint(bytes, ref offset);
                var number = tag >> 3;
                var wireType = (int)(tag & 7);
                if (number == 0 || number > 536_870_911) return false;
                switch (wireType)
                {
                    case 0:
                        fields.Add(new Field((int)number, 0, ProtobufWire.ReadVarint(bytes, ref offset), []));
                        break;
                    case 1:
                        if (offset + 8 > bytes.Length) return false;
                        fields.Add(new Field((int)number, 1, BitConverter.ToUInt64(bytes, offset), []));
                        offset += 8;
                        break;
                    case 2:
                        var length = ProtobufWire.ReadVarint(bytes, ref offset);
                        if (length > (ulong)(bytes.Length - offset)) return false;
                        fields.Add(new Field((int)number, 2, 0, bytes[offset..(offset + (int)length)]));
                        offset += (int)length;
                        break;
                    case 5:
                        if (offset + 4 > bytes.Length) return false;
                        fields.Add(new Field((int)number, 5, BitConverter.ToUInt32(bytes, offset), []));
                        offset += 4;
                        break;
                    default:
                        return false;
                }
            }
            return fields.Count > 0;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool TryReadPackedVarints(byte[] bytes, out List<ulong> values)
    {
        values = [];
        var offset = 0;
        try
        {
            while (offset < bytes.Length)
                values.Add(ProtobufWire.ReadVarint(bytes, ref offset));
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool TryGetText(byte[] bytes, out string text)
    {
        text = string.Empty;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        return text.All(c => !char.IsControl(c) || c is '\n' or '\r' or '\t');
    }

    private static string Escape(string text) =>
        text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");

    private static string StripSuffix(string path, params string[] suffixes)
    {
        foreach (var suffix in suffixes)
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return path[..^suffix.Length];
        return path;
    }

    /// <summary>
    /// Reads the request line from a sibling capture (.meta.json, a server response) or
    /// gap record (.request.json, a client request).
    /// </summary>
    private static (string? Label, string? PathAndQuery, string? KeyKind) ReadSiblingMeta(string basePath)
    {
        foreach (var (suffix, kind) in new[] { (".meta.json", "server"), (".request.json", "client") })
        {
            var path = basePath + suffix;
            if (!File.Exists(path)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                var root = document.RootElement;
                var method = root.TryGetProperty("method", out var m) ? m.GetString() : null;
                var host = root.TryGetProperty("host", out var h) ? h.GetString() : null;
                var pathAndQuery = root.TryGetProperty("pathAndQuery", out var p) ? p.GetString() : null;
                var role = kind == "server" ? "response" : "request";
                return ($"{role} for {method} {host}{pathAndQuery}", pathAndQuery, kind);
            }
            catch (JsonException)
            {
            }
        }
        return (null, null, null);
    }

    private static string? GetUserId(string? pathAndQuery)
    {
        if (pathAndQuery is null) return null;
        var query = pathAndQuery.IndexOf('?') is var index and >= 0 ? pathAndQuery[(index + 1)..] : string.Empty;
        var value = HttpUtility.ParseQueryString(query)["user_id"];
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

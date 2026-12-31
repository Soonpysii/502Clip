using System.Globalization;
using System.IO;

namespace AgyClip.Cli;

public sealed class ParsedCliCommand
{
    public bool IsLocalOnly { get; set; }
    public string? LocalAction { get; set; }
    public string Command { get; set; } = string.Empty;
    public Dictionary<string, object?> Args { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Pretty { get; set; }
    public bool Raw { get; set; }
    public int TimeoutMs { get; set; } = 60_000;
    public string? PipeName { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// Pure command-line parser for `502clip-cli`. Zero UI dependencies; produces JSON-ready command payloads.
/// </summary>
public static class CliCommandParser
{
    public static ParsedCliCommand Parse(
        string[]? rawArgs,
        Func<string>? readStdin = null,
        Func<string, string>? readTextFile = null)
    {
        var result = new ParsedCliCommand();
        if (rawArgs is null || rawArgs.Length == 0)
        {
            result.IsLocalOnly = true;
            result.LocalAction = "help";
            return result;
        }

        readStdin ??= () => Console.In.ReadToEnd();
        readTextFile ??= path => File.ReadAllText(path, new System.Text.UTF8Encoding(false));

        // 1. Extract global flags while preserving positional arguments and command-local options
        var tokens = new List<string>(rawArgs.Length);
        bool afterDoubleDash = false;
        for (int i = 0; i < rawArgs.Length; i++)
        {
            string a = rawArgs[i];
            if (afterDoubleDash)
            {
                tokens.Add(a);
                continue;
            }
            if (a == "--")
            {
                afterDoubleDash = true;
                tokens.Add(a);
                continue;
            }
            if (a == "--json")
            {
                result.Pretty = false;
                result.Raw = false;
                continue;
            }
            if (a == "--pretty")
            {
                result.Pretty = true;
                continue;
            }
            if (a == "--raw")
            {
                result.Raw = true;
                continue;
            }
            if (a == "--timeout-ms" && i + 1 < rawArgs.Length && int.TryParse(rawArgs[i + 1], out int tmo) && tmo > 0)
            {
                result.TimeoutMs = tmo;
                i++;
                continue;
            }
            if (a == "--pipe" && i + 1 < rawArgs.Length)
            {
                result.PipeName = rawArgs[++i];
                continue;
            }
            tokens.Add(a);
        }

        if (tokens.Count == 0)
        {
            result.IsLocalOnly = true;
            result.LocalAction = "help";
            return result;
        }

        string first = tokens[0].ToLowerInvariant();
        if (first is "help" or "--help" or "-h")
        {
            result.IsLocalOnly = true;
            result.LocalAction = "help";
            return result;
        }
        if (first is "version" or "--version" or "-v")
        {
            result.IsLocalOnly = true;
            result.LocalAction = "version";
            return result;
        }
        if (first == "skill-path")
        {
            result.IsLocalOnly = true;
            result.LocalAction = "skill-path";
            return result;
        }
        if (first == "ping")
        {
            result.Command = "ping";
            return result;
        }
        if (first == "peers")
        {
            result.Command = "peers";
            ParsePeerFlags(tokens, 1, result);
            return result;
        }

        if (first != "remote")
        {
            result.Error = $"Unknown command '{tokens[0]}'. Run `502clip-cli --help` for usage.";
            return result;
        }

        if (tokens.Count < 2)
        {
            result.Error = "Missing `remote` subcommand. Run `502clip-cli --help` for usage.";
            return result;
        }

        string sub = tokens[1].ToLowerInvariant();
        var rest = tokens.Skip(2).ToList();

        switch (sub)
        {
            case "connect":
                result.Command = "remote.connect";
                ParseConnect(rest, result);
                break;

            case "sessions":
                result.Command = "remote.sessions";
                break;

            case "status":
                result.Command = "remote.status";
                ParsePeerOnly(rest, result);
                break;

            case "watch":
                result.Command = "remote.watch";
                ParsePeerOnly(rest, result);
                break;

            case "display":
                result.Command = "remote.display";
                ParseDisplay(rest, result);
                break;

            case "privacy":
                result.Command = "remote.privacy";
                ParsePrivacy(rest, result);
                break;

            case "disconnect":
                result.Command = "remote.disconnect";
                ParseDisconnect(rest, result);
                break;

            case "screenshot":
                result.Command = "remote.screenshot";
                ParseScreenshot(rest, result);
                break;

            case "ocr":
                result.Command = "remote.ocr";
                ParseOcr(rest, result);
                break;

            case "move":
                result.Command = "remote.move";
                ParseMoveOrScroll(rest, result, isScroll: false);
                break;

            case "click":
                result.Command = "remote.click";
                ParseClick(rest, result);
                break;

            case "mouse-down":
                result.Command = "remote.mouse_down";
                ParseClick(rest, result);
                break;

            case "mouse-up":
                result.Command = "remote.mouse_up";
                ParseClick(rest, result);
                break;

            case "drag":
                result.Command = "remote.drag";
                ParseDrag(rest, result);
                break;

            case "scroll":
                result.Command = "remote.scroll";
                ParseMoveOrScroll(rest, result, isScroll: true);
                break;

            case "key":
                result.Command = "remote.key";
                ParseKey(rest, result);
                break;

            case "key-down":
                result.Command = "remote.key_down";
                ParseKey(rest, result);
                break;

            case "key-up":
                result.Command = "remote.key_up";
                ParseKey(rest, result);
                break;

            case "type":
                result.Command = "remote.type";
                ParseType(rest, result, readStdin, readTextFile);
                break;

            case "release-all":
                result.Command = "remote.release_all";
                ParsePeerOnly(rest, result);
                break;

            case "clip-get":
                result.Command = "remote.clip_get";
                ParseClipGet(rest, result);
                break;

            case "clip-set":
                result.Command = "remote.clip_set";
                ParseClipSet(rest, result, readStdin, readTextFile);
                break;

            case "send-file":
                result.Command = "remote.send_file";
                ParseSendFile(rest, result);
                break;

            default:
                result.Error = $"Unknown `remote` subcommand '{sub}'. Run `502clip-cli --help` for usage.";
                break;
        }

        return result;
    }

    private static void ParsePeerFlags(List<string> tokens, int startIndex, ParsedCliCommand r)
    {
        for (int i = startIndex; i < tokens.Count; i++)
        {
            string a = tokens[i];
            if (a == "--refresh") r.Args["refresh"] = true;
            else if (a == "--wait-ms" && TryReadNextInt(tokens, ref i, out int w)) r.Args["waitMs"] = w;
            else { r.Error = $"Unknown flag '{a}' for `peers`."; return; }
        }
    }

    private static void ParsePeerOnly(List<string> rest, ParsedCliCommand r)
    {
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else { r.Error = $"Unknown argument '{a}'."; return; }
        }
    }

    private static void ParseConnect(List<string> rest, ParsedCliCommand r)
    {
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--view-only") r.Args["viewOnly"] = true;
            else if (a == "--watch") r.Args["watch"] = true;
            else if (a == "--privacy") r.Args["privacy"] = true;
            else if (a == "--connect-timeout-ms" && TryReadNextInt(rest, ref i, out int t)) r.Args["timeoutMs"] = t;
            else if (a.StartsWith("--", StringComparison.Ordinal)) { r.Error = $"Unknown flag '{a}'."; return; }
            else if (!r.Args.ContainsKey("target")) r.Args["target"] = a;
            else { r.Error = $"Unexpected positional argument '{a}'."; return; }
        }
        if (!r.Args.ContainsKey("target"))
            r.Error = "Usage: 502clip-cli remote connect <name|deviceId|ip[:port]> [--watch] [--privacy] [--view-only]";
    }

    private static void ParseDisplay(List<string> rest, ParsedCliCommand r)
    {
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (int.TryParse(a, out int idx) && !r.Args.ContainsKey("index")) r.Args["index"] = idx;
            else { r.Error = $"Unknown argument '{a}'."; return; }
        }
        if (!r.Args.ContainsKey("index"))
            r.Error = "Usage: 502clip-cli remote display <index> [--peer <name|ip>]";
    }

    private static void ParsePrivacy(List<string> rest, ParsedCliCommand r)
    {
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (a.Equals("on", StringComparison.OrdinalIgnoreCase) || a.Equals("true", StringComparison.OrdinalIgnoreCase))
                r.Args["enable"] = true;
            else if (a.Equals("off", StringComparison.OrdinalIgnoreCase) || a.Equals("false", StringComparison.OrdinalIgnoreCase))
                r.Args["enable"] = false;
            else { r.Error = $"Invalid privacy argument '{a}'. Use `on` or `off`."; return; }
        }
        if (!r.Args.ContainsKey("enable"))
            r.Error = "Usage: 502clip-cli remote privacy <on|off> [--peer <name|ip>]";
    }

    private static void ParseDisconnect(List<string> rest, ParsedCliCommand r)
    {
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--all") r.Args["all"] = true;
            else if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else { r.Error = $"Unknown argument '{a}'."; return; }
        }
    }

    private static void ParseScreenshot(List<string> rest, ParsedCliCommand r)
    {
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a is "-o" or "--output" && i + 1 < rest.Count) r.Args["output"] = rest[++i];
            else if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (a == "--region" && i + 1 < rest.Count) r.Args["region"] = rest[++i];
            else if (a == "--format" && i + 1 < rest.Count) r.Args["format"] = rest[++i];
            else if (a == "--scale" && TryReadNextDouble(rest, ref i, out double sc)) r.Args["scale"] = sc;
            else if (a == "--max-width" && TryReadNextInt(rest, ref i, out int mw)) r.Args["maxWidth"] = mw;
            else if (a == "--quality" && TryReadNextInt(rest, ref i, out int q)) r.Args["quality"] = q;
            else if (a == "--grid") r.Args["grid"] = true;
            else if (a == "--grid-step" && TryReadNextInt(rest, ref i, out int gs)) r.Args["gridStep"] = gs;
            else if (a == "--wait-fresh-ms" && TryReadNextInt(rest, ref i, out int wf)) r.Args["waitFreshMs"] = wf;
            else { r.Error = $"Unknown flag '{a}' for `remote screenshot`."; return; }
        }
    }

    private static void ParseOcr(List<string> rest, ParsedCliCommand r)
    {
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (a == "--region" && i + 1 < rest.Count) r.Args["region"] = rest[++i];
            else if (a == "--find" && i + 1 < rest.Count) r.Args["find"] = rest[++i];
            else { r.Error = $"Unknown flag '{a}' for `remote ocr`."; return; }
        }
    }

    private static void ParseClick(List<string> rest, ParsedCliCommand r)
    {
        var pos = new List<string>(2);
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (a == "--button" && i + 1 < rest.Count) r.Args["button"] = rest[++i];
            else if (a == "--double") r.Args["double"] = true;
            else if (a == "--count" && TryReadNextInt(rest, ref i, out int cnt)) r.Args["count"] = cnt;
            else if (a == "--norm") r.Args["norm"] = true;
            else if (a.StartsWith("--", StringComparison.Ordinal)) { r.Error = $"Unknown flag '{a}'."; return; }
            else pos.Add(a);
        }
        if (pos.Count != 2 || !TryParseDouble(pos[0], out double x) || !TryParseDouble(pos[1], out double y))
        {
            r.Error = "Usage: 502clip-cli remote click <x> <y> [--button left|right|middle|x1|x2] [--double] [--count N] [--norm] [--peer <name>]";
            return;
        }
        r.Args["x"] = x;
        r.Args["y"] = y;
    }

    private static void ParseMoveOrScroll(List<string> rest, ParsedCliCommand r, bool isScroll)
    {
        var pos = new List<string>(3);
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (a == "--norm") r.Args["norm"] = true;
            else if (isScroll && a == "--delta-x" && TryReadNextInt(rest, ref i, out int dx)) r.Args["deltaX"] = dx;
            else if (a.StartsWith("--", StringComparison.Ordinal)) { r.Error = $"Unknown flag '{a}'."; return; }
            else pos.Add(a);
        }

        if (isScroll)
        {
            if (pos.Count != 3 || !TryParseDouble(pos[0], out double sx) || !TryParseDouble(pos[1], out double sy) || !int.TryParse(pos[2], out int dy))
            {
                r.Error = "Usage: 502clip-cli remote scroll <x> <y> <deltaY> [--delta-x N] [--norm] [--peer <name>]";
                return;
            }
            r.Args["x"] = sx;
            r.Args["y"] = sy;
            r.Args["deltaY"] = dy;
        }
        else
        {
            if (pos.Count != 2 || !TryParseDouble(pos[0], out double mx) || !TryParseDouble(pos[1], out double my))
            {
                r.Error = "Usage: 502clip-cli remote move <x> <y> [--norm] [--peer <name>]";
                return;
            }
            r.Args["x"] = mx;
            r.Args["y"] = my;
        }
    }

    private static void ParseDrag(List<string> rest, ParsedCliCommand r)
    {
        var pos = new List<string>(4);
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (a == "--button" && i + 1 < rest.Count) r.Args["button"] = rest[++i];
            else if (a == "--steps" && TryReadNextInt(rest, ref i, out int st)) r.Args["steps"] = st;
            else if (a == "--duration-ms" && TryReadNextInt(rest, ref i, out int dm)) r.Args["durationMs"] = dm;
            else if (a == "--norm") r.Args["norm"] = true;
            else if (a.StartsWith("--", StringComparison.Ordinal)) { r.Error = $"Unknown flag '{a}'."; return; }
            else pos.Add(a);
        }
        if (pos.Count != 4 ||
            !TryParseDouble(pos[0], out double x1) || !TryParseDouble(pos[1], out double y1) ||
            !TryParseDouble(pos[2], out double x2) || !TryParseDouble(pos[3], out double y2))
        {
            r.Error = "Usage: 502clip-cli remote drag <x1> <y1> <x2> <y2> [--button left|right|middle] [--steps N] [--duration-ms MS] [--norm]";
            return;
        }
        r.Args["x1"] = x1;
        r.Args["y1"] = y1;
        r.Args["x2"] = x2;
        r.Args["y2"] = y2;
    }

    private static void ParseKey(List<string> rest, ParsedCliCommand r)
    {
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (a.StartsWith("--", StringComparison.Ordinal)) { r.Error = $"Unknown flag '{a}'."; return; }
            else if (!r.Args.ContainsKey("keys")) r.Args["keys"] = a;
            else { r.Error = $"Unexpected argument '{a}'."; return; }
        }
        if (!r.Args.ContainsKey("keys"))
            r.Error = "Usage: 502clip-cli remote key <chord> (e.g. Enter, Ctrl+S, Alt+F4, Win+R)";
    }

    private static void ParseType(List<string> rest, ParsedCliCommand r, Func<string> readStdin, Func<string, string> readTextFile)
    {
        bool useStdin = false;
        bool endOfOptions = false;
        string? textFile = null;
        string? literal = null;
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (!endOfOptions && a == "--") { endOfOptions = true; continue; }
            if (!endOfOptions && a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (!endOfOptions && a == "--paste") r.Args["paste"] = true;
            else if (!endOfOptions && a == "--enter") r.Args["enter"] = true;
            else if (!endOfOptions && a == "--delay-ms" && TryReadNextInt(rest, ref i, out int d)) r.Args["delayMs"] = d;
            else if (!endOfOptions && a == "--stdin") useStdin = true;
            else if (!endOfOptions && a == "--text-file" && i + 1 < rest.Count) textFile = rest[++i];
            else if (!endOfOptions && a.StartsWith("--", StringComparison.Ordinal)) { r.Error = $"Unknown flag '{a}'."; return; }
            else if (literal is null) literal = a;
            else { r.Error = $"Unexpected argument '{a}'."; return; }
        }

        if (useStdin) r.Args["text"] = readStdin();
        else if (!string.IsNullOrWhiteSpace(textFile))
        {
            try { r.Args["text"] = readTextFile(textFile!); }
            catch (Exception ex) { r.Error = $"Failed to read text file: {ex.Message}"; return; }
        }
        else if (literal is not null) r.Args["text"] = literal;
        else r.Error = "Usage: 502clip-cli remote type <text> | --stdin | --text-file <path> [--paste] [--enter] [--delay-ms N]";
    }

    private static void ParseClipGet(List<string> rest, ParsedCliCommand r)
    {
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (a == "--copy") r.Args["copy"] = true;
            else if (a == "--wait-ms" && TryReadNextInt(rest, ref i, out int w)) r.Args["waitMs"] = w;
            else { r.Error = $"Unknown flag '{a}'."; return; }
        }
    }

    private static void ParseClipSet(List<string> rest, ParsedCliCommand r, Func<string> readStdin, Func<string, string> readTextFile)
    {
        bool useStdin = false;
        bool endOfOptions = false;
        string? textFile = null;
        string? literal = null;
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (!endOfOptions && a == "--") { endOfOptions = true; continue; }
            if (!endOfOptions && a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (!endOfOptions && a == "--stdin") useStdin = true;
            else if (!endOfOptions && a == "--text-file" && i + 1 < rest.Count) textFile = rest[++i];
            else if (!endOfOptions && a.StartsWith("--", StringComparison.Ordinal)) { r.Error = $"Unknown flag '{a}'."; return; }
            else if (literal is null) literal = a;
            else { r.Error = $"Unexpected argument '{a}'."; return; }
        }

        if (useStdin) r.Args["text"] = readStdin();
        else if (!string.IsNullOrWhiteSpace(textFile))
        {
            try { r.Args["text"] = readTextFile(textFile!); }
            catch (Exception ex) { r.Error = $"Failed to read text file: {ex.Message}"; return; }
        }
        else if (literal is not null) r.Args["text"] = literal;
        else r.Error = "Usage: 502clip-cli remote clip-set <text> | --stdin | --text-file <path>";
    }

    private static void ParseSendFile(List<string> rest, ParsedCliCommand r)
    {
        var paths = new List<string>();
        for (int i = 0; i < rest.Count; i++)
        {
            string a = rest[i];
            if (a == "--peer" && i + 1 < rest.Count) r.Args["peer"] = rest[++i];
            else if (a.StartsWith("--", StringComparison.Ordinal)) { r.Error = $"Unknown flag '{a}'."; return; }
            else paths.Add(a);
        }
        if (paths.Count == 0)
        {
            r.Error = "Usage: 502clip-cli remote send-file <path...> [--peer <name|ip>]";
            return;
        }
        r.Args["paths"] = paths;
    }

    private static bool TryReadNextInt(List<string> tokens, ref int index, out int value)
    {
        value = 0;
        if (index + 1 >= tokens.Count) return false;
        if (!int.TryParse(tokens[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return false;
        index++;
        return true;
    }

    private static bool TryReadNextDouble(List<string> tokens, ref int index, out double value)
    {
        value = 0;
        if (index + 1 >= tokens.Count) return false;
        if (!TryParseDouble(tokens[index + 1], out value)) return false;
        index++;
        return true;
    }

    private static bool TryParseDouble(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}

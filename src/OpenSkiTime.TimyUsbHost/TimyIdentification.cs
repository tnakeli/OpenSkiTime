#if NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Linq;
#endif
using System.Globalization;
using System.Text;

namespace OpenSkiTime.TimyUsbHost;

// A Timy has no USB serial number: Windows names it by its USB port. The device itself reports its hardware number (HW_SN
// in the Timy's info menu) when asked with TIMYINIT, which ALGE's manuals list as "output of Timy hardware number".
// It is asked once it sends something (its program runs), or shortly after connecting when it stays quiet, and again when
// it does not answer. Every connection is announced once as named or not named; a later answer still names it. The answer
// is device input like any other and is forwarded unchanged as well.
// A named Timy is then asked for the serial number printed under it (DEVNR?: Timy3 and newer Timy2 programs know it, an
// original Timy answers NOT) and for its program version (NSF?). Both are announced together, empty when not known.
// Kept independent of WinForms and ALGE's library so it can be tested. Used on the host's one event thread.
internal sealed class TimyIdentification(Action<object, string> ask, Action<string, string> named, Action<string, string, string> detailed)
{
    public const string Query = "TIMYINIT\r", NumberQuery = "DEVNR?\r", FirmwareQuery = "NSF?\r";
    private const string Reply = "HW_SN", NumberReply = "DEVNR", FirmwareReply = "NSF", NotSupported = "NOT";
    // Milliseconds: a quiet Timy is asked after this time, and an answer may take this long.
    internal const long QuietDelay = 1500, AnswerTime = 1000, LaterInterval = 10000;
    // Asked this often before the Timy counts as not named, and at most this often in one connection.
    internal const int FirstQueries = 3, MaximumQueries = 12, DetailQueries = 2;
    private const int MaximumLine = 256, MaximumDetail = 20;
    private static readonly char[] s_separators = { ' ', '\t', '\0' };
    private static readonly char[] s_punctuation = { ':', '=' };

    private sealed class Timy(object device, long connectedAt)
    {
        public readonly object Device = device;
        public readonly long ConnectedAt = connectedAt;
        public readonly StringBuilder Line = new StringBuilder();
        public long AskedAt;
        public int Queries;
        public bool Announced, Named;
        // The detail being asked for once the Timy is named: null before that and when both are done.
        public string? Detail;
        public string Number = "", Firmware = "";
    }

    private readonly Dictionary<string, Timy> _timys = new Dictionary<string, Timy>(StringComparer.OrdinalIgnoreCase);

    public void Connected(string id, object device, long now) => _timys[id] = new Timy(device, now);

    public void Received(string id, string text, long now)
    {
        if (!_timys.TryGetValue(id, out var timy) || (timy.Named && timy.Detail is null)) { return; }
        foreach (var c in text)
        {
            if (c is not ('\r' or '\n')) { if (timy.Line.Length < MaximumLine) { timy.Line.Append(c); } continue; }
            var line = timy.Line.ToString().Trim(s_separators);
            timy.Line.Clear();
            if (timy.Named)
            {
                if (timy.Detail is not { } detail || !IsReply(detail, line)) { continue; }
                if (detail == NumberQuery) { timy.Number = Number(line); } else { timy.Firmware = Firmware(line); }
                NextDetail(id, timy, now);
                continue;
            }
            var serial = Serial(line);
            if (serial.Length == 0) { continue; }
            timy.Named = timy.Announced = true;
            named(id, serial);
            NextDetail(id, timy, now);
        }
        if (timy.Named) { return; }
        if (timy.Queries == 0 || (timy.Announced && timy.Queries < MaximumQueries && now - timy.AskedAt >= LaterInterval)) { Ask(timy, now); }
    }

    public void Disconnected(string id)
    {
        if (!_timys.TryGetValue(id, out var timy)) { return; }
        _timys.Remove(id);
        if (!timy.Announced) { named(id, ""); }
        if (timy.Detail is not null) { detailed(id, timy.Number, timy.Firmware); }
    }

    // Called regularly: asks a quiet Timy and repeats an unanswered question.
    public void Tick(long now)
    {
        foreach (var entry in _timys.Where(x => !x.Value.Announced).ToArray())
        {
            var timy = entry.Value;
            if (timy.Queries == 0) { if (now - timy.ConnectedAt >= QuietDelay) { Ask(timy, now); } }
            else if (now - timy.AskedAt < AnswerTime) { continue; }
            else if (timy.Queries < FirstQueries) { Ask(timy, now); }
            else { timy.Announced = true; named(entry.Key, ""); }
        }
        foreach (var entry in _timys.Where(x => x.Value.Detail is not null && now - x.Value.AskedAt >= AnswerTime).ToArray())
        {
            if (entry.Value.Queries < DetailQueries) { Ask(entry.Value, now); } else { NextDetail(entry.Key, entry.Value, now); }
        }
    }

    private void NextDetail(string id, Timy timy, long now)
    {
        timy.Detail = timy.Detail switch { null => NumberQuery, NumberQuery => FirmwareQuery, _ => null };
        timy.Queries = 0;
        if (timy.Detail is null) { detailed(id, timy.Number, timy.Firmware); } else { Ask(timy, now); }
    }

    private void Ask(Timy timy, long now) { timy.Queries++; timy.AskedAt = now; ask(timy.Device, timy.Detail ?? Query); }

    private static bool IsReply(string query, string line) => line == NotSupported
        || line.StartsWith(query == NumberQuery ? NumberReply : FirmwareReply, StringComparison.Ordinal);

    // "DEVNR180000321" is the number printed under the device. Empty when the Timy has none stored (blank or zeros).
    internal static string Number(string line)
    {
        var number = line.StartsWith(NumberReply, StringComparison.Ordinal) ? line.Substring(NumberReply.Length).Trim(s_separators) : "";
        return number.Length <= MaximumDetail && number.All(IsLetterOrDigit) && number.Any(x => x != '0') ? number : "";
    }

    // "NSFFV24C1" is program version "V24.C1", as ALGE writes it; another form is kept as it is.
    internal static string Firmware(string line)
    {
        if (!line.StartsWith(FirmwareReply, StringComparison.Ordinal)) { return ""; }
        var version = line.Substring(FirmwareReply.Length).Trim(s_separators);
        if (version.StartsWith("FV", StringComparison.Ordinal)) { version = version.Substring(1); }
        if (version.Length is 0 or > MaximumDetail || !version.All(x => x > ' ' && x < 127)) { return ""; }
        return version.Length == 5 && version[0] == 'V' && version.All(IsLetterOrDigit) ? version.Insert(3, ".") : version;
    }

    private static bool IsLetterOrDigit(char x) => x is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    // The number of an answer such as "HW_SN = 00000009a848" (the line's last word), in hexadecimal as the Timy shows it in
    // its info menu, without leading zeros. It is not the number printed under the device (DEVNR). Empty
    // for any other line and for a device without a number of its own (all zeros).
    internal static string Serial(string line)
    {
        var start = line.IndexOf(Reply, StringComparison.OrdinalIgnoreCase);
        if (start < 0) { return ""; }
        var last = line.Substring(start + Reply.Length).Split(s_separators, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        var digits = last.Trim(s_punctuation);
        return digits.Length is >= 4 and <= 16
            && ulong.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number) && number != 0
            ? number.ToString("X", CultureInfo.InvariantCulture) : "";
    }
}

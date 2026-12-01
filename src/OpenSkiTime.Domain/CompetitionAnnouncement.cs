using System.Buffers;
using System.Text;

namespace OpenSkiTime.Domain;

public sealed record CompetitionAnnouncement(long Id, string Text, DateTimeOffset PostedAt, string Operator);

public static class AnnouncementRules
{
    public const int MaxCharacters = 250;
    public const int MaxActive = 10;

    public static bool IsValidText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) { return false; }
        var remaining = text.AsSpan();
        var count = 0;
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done
                || Rune.IsControl(rune) || ++count > MaxCharacters) { return false; }
            remaining = remaining[consumed..];
        }
        return true;
    }
}

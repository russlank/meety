using System.Text;

namespace Meety.Server.Conferences;

/// <summary>An application's own value for one participant of a meeting. Meety compares it and nothing
/// else: it is never stored, logged or shown.</summary>
internal static class ParticipantValue
{
    public const int MaxLength = 128;

    /// <summary>Text that is not valid Unicode is refused: two such values could become the same bytes,
    /// and with them the same participant.</summary>
    public static bool IsValid(string value)
    {
        if (value.Length is 0 or > MaxLength || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        ReadOnlySpan<char> remaining = value;
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out Rune rune, out int consumed) != System.Buffers.OperationStatus.Done || Rune.IsControl(rune))
            {
                return false;
            }

            remaining = remaining[consumed..];
        }

        return true;
    }
}

using System.Runtime.CompilerServices;

namespace NtfyBar.Core;

/// <summary>Confirmed parts of the original send, in text, image and file order.</summary>
public sealed record SendProgress(bool TextSent = false, bool ImageSent = false, int FilesSent = 0)
{
    public int Count => (TextSent ? 1 : 0) + (ImageSent ? 1 : 0) + FilesSent;

    public (string? Text, byte[]? Image, IReadOnlyList<string> Files) Remaining(string? text, byte[]? image, IReadOnlyList<string> files) =>
        (TextSent ? null : text, ImageSent ? null : image, files.Skip(FilesSent).ToArray());
}

public static class SendOutcomeProgress
{
    private static readonly ConditionalWeakTable<SendOutcome, SendProgress> Confirmed = new();
    private static readonly SendProgress Empty = new();

    // SendOutcome's legacy record lives in Outgoing.cs. Keep its constructor and equality intact.
    extension(SendOutcome outcome)
    {
        public SendProgress Progress => Confirmed.TryGetValue(outcome, out var progress) ? progress : Empty;
    }

    internal static SendOutcome Track(this SendOutcome outcome, SendProgress progress)
    {
        Confirmed.Add(outcome, progress);
        return outcome;
    }
}

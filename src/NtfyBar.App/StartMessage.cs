using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NtfyBar.Core;
using PadinaKit;

namespace NtfyBar.App;

internal sealed record StartRequest(StartOptions Options, string? ToastArguments = null, Guid? ReceiptId = null);

/// <summary>The kit accepts one line up to 16 KiB. Explorer can hand us a longer file list.</summary>
internal sealed class StartMessage(string folder)
{
    private const int PipeLimit = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly DpapiProtector protector = new();

    internal string Prepare(StartRequest request)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Json);
        if (bytes.Length < PipeLimit) return Encoding.UTF8.GetString(bytes);

        var id = Guid.NewGuid();
        KitFiles.Write(FileFor(id), protector.Protect(bytes));
        return "@" + id.ToString("N");
    }

    internal StartRequest? Take(string message)
    {
        try
        {
            if (!TryReference(message, out var id)) return JsonSerializer.Deserialize<StartRequest>(message, Json);
            var path = FileFor(id);
            if (KitFiles.ReadIfThere(path) is not { } bytes) return null;
            Remove(path);
            return JsonSerializer.Deserialize<StartRequest>(protector.Unprotect(bytes), Json);
        }
        catch (Exception e) when (e is JsonException or CryptographicException) { return null; }
    }

    internal void Abandon(string message)
    {
        if (TryReference(message, out var id)) Remove(FileFor(id));
    }

    internal Guid RequestReceipt()
    {
        var id = Guid.NewGuid();
        KitFiles.Write(ReceiptFile(id), []);
        return id;
    }

    internal bool Accept(StartRequest request)
    {
        if (request.ReceiptId is not { } id) return true;
        try
        {
            File.Move(ReceiptFile(id), ReceiptFile(id) + ".accepted");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal bool WaitForReceipt(Guid id, TimeSpan limit)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var accepted = ReceiptFile(id) + ".accepted";
        while (!File.Exists(accepted) && clock.Elapsed < limit) Thread.Sleep(25);
        // Cancel before checking the result: the receiver either moved the file first or can no longer accept it.
        Remove(ReceiptFile(id));
        var received = File.Exists(accepted);
        Remove(accepted);
        return received;
    }

    private string ReceiptFile(Guid id) => Path.Combine(folder, id.ToString("N") + ".start-receipt");

    internal void Sweep()
    {
        if (!Directory.Exists(folder)) return;
        try
        {
            var before = DateTime.UtcNow.AddMinutes(-10);
            foreach (var path in Directory.EnumerateFiles(folder, "*.start*"))
                if (File.GetLastWriteTimeUtc(path) < before) Remove(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static bool TryReference(string message, out Guid id) =>
        Guid.TryParseExact(message.StartsWith('@') ? message.AsSpan(1) : [], "N", out id);

    private string FileFor(Guid id) => Path.Combine(folder, id.ToString("N") + ".start");

    private static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

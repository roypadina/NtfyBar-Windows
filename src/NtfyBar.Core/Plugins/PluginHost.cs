using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Jint;
using Jint.Constraints;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Interop;

namespace NtfyBar.Core;

/// <summary>The worker entry point. Its only I/O is the supplied pipe pair.</summary>
public static class PluginHost
{
    public const string Argument = "--plugin-host";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(1);

    public static int Run(Stream input, Stream output)
    {
        (string Id, long Revision, Runtime Runtime)? engine = null;
        var hasRun = false;
        try
        {
            while (PluginWire.Read(input) is { } frame)
            {
                if (!frame.Fields("type", "turn", "id", "script", "grants", "hook", "mode", "arguments", "revision", "preview")
                    || frame.Field("type").Text() != "run" || frame.Field("id").Text() is not { } id
                    || frame.Field("turn").Text() is not { } turn || !Guid.TryParseExact(turn, "N", out _)
                    || !PluginManifest.ValidId(id) || frame.Field("revision").ValueKind != JsonValueKind.Number
                    || !frame.Field("revision").TryGetInt64(out var revision) || revision <= 0
                    || frame.Field("preview").ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    || frame.Field("hook").Text() is not { } hook || !PluginManifest.Identifier(hook)
                    || frame.Field("mode").Text() is not ("condition" or "action" or "button")
                    || frame.Field("arguments").ValueKind != JsonValueKind.Array
                    || frame.Field("arguments").GetArrayLength() != (frame.Field("mode").Text() == "button" ? 3 : 2)
                    || frame.Field("grants").ValueKind != JsonValueKind.Array)
                    return 2;

                var grants = frame.Field("grants").EnumerateArray().Select(p => p.Text()).ToArray();
                if (grants.Distinct().Count() != grants.Length || grants.Any(p => p is null || !PluginPermissions.Consent.ContainsKey(p)))
                    return 2;
                var mode = frame.Field("mode").Text()!;
                var preview = frame.Field("preview").GetBoolean();
                var script = frame.Field("script");
                if (!script.Null() && (script.ValueKind != JsonValueKind.String || !script.TryGetBytesFromBase64(out var bytes)
                    || bytes.Length > PluginManifest.MaxFileBytes)) return 2;

                if (preview && hasRun) return 2;
                hasRun = true;
                var loaded = engine is not null;
                try
                {
                    Runtime runtime;
                    if (!script.Null())
                    {
                        if (loaded) return 2;
                        runtime = new Runtime(new UTF8Encoding(false, true).GetString(script.GetBytesFromBase64()), grants!, input, output);
                        if (!preview) engine = (id, revision, runtime);
                        loaded = true;
                    }
                    else
                    {
                        if (preview || engine is not { } saved || saved.Id != id || saved.Revision != revision
                            || !saved.Runtime.Grants.SequenceEqual(grants)) return 2;
                        runtime = saved.Runtime;
                    }
                    var result = runtime.Run(turn, hook, mode, frame.Field("arguments"));
                    try { PluginSupervisor.ValidateResult(mode, result); }
                    catch (InvalidDataException) { throw new PluginResultException(); }
                    PluginWire.Write(output, new { type = "result", turn, result = (JsonElement?)result });
                    if (preview) return 0;
                }
                catch (MissingHookException)
                {
                    PluginWire.Write(output, new { type = "error", turn, reason = "missing" });
                }
                catch (TimeoutException)
                {
                    PluginWire.Write(output, new { type = "error", turn, reason = "timeout" });
                    // A terminated context may contain undrained jobs and partially changed globals.
                    return 0;
                }
                catch (MemoryLimitExceededException)
                {
                    PluginWire.Write(output, new { type = "error", turn, reason = "memory" });
                    return 0;
                }
                catch (Exception ex) when (ex is JavaScriptException or RecursionDepthOverflowException or
                    Acornima.ParseErrorException or DecoderFallbackException or PluginResultException)
                {
                    PluginWire.Write(output, new { type = "error", turn, reason = loaded ? "script" : "load" });
                    // An initialization error needs a fresh process. Regular hook failures are drained.
                    if (!loaded) return 0;
                }
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or ObjectDisposedException)
        {
            return 2;
        }
    }

    private sealed class PluginResultException : Exception;
    private sealed class MissingHookException : Exception;

    private sealed class Runtime
    {
        private readonly Jint.Engine _engine;
        private readonly JsValue _parse, _stringify, _dispatch;
        private readonly OperationDeadlineConstraint _deadline = new();
        private readonly Stream _input, _output;
        private string? _turn;
        private int _calls, _attempts;
        private TimeSpan _remaining;
        private long _resumed;

        public string[] Grants { get; }

        internal Runtime(string script, string[] grants, Stream input, Stream output)
        {
            (_input, _output, Grants) = (input, output, grants);
            _engine = new(o =>
            {
                o.Constraint(_deadline);
                o.Constraints.RegexTimeout = TimeSpan.FromMilliseconds(850);
                o.Constraints.PromiseTimeout = Budget;
                o.LimitMemory(32_000_000);
                o.Constraints.MaxArraySize = 2_000_000;
                o.LimitRecursion(128);
                o.Constraints.StackOverflowGuard = true;
                o.DisableStringCompilation();
                o.Interop.Enabled = false;
                o.Interop.AllowGetType = false;
                o.Interop.AllowSystemReflection = false;
                o.Modules.RegisterRequire = false;
                // Keep Jint's disabled module loader. Packages run as scripts with no imports.
            });
            _parse = _engine.Evaluate("JSON.parse");
            _stringify = _engine.Evaluate("JSON.stringify");
            _dispatch = _engine.Evaluate("""
                ((global, apply, parse, stringify) => (name, input, mode) => {
                  const hook = global[name];
                  if (typeof hook !== 'function') return null;
                  const result = apply(hook, undefined, parse(input));
                  if (mode === 'condition') {
                    if (typeof result !== 'boolean') throw new TypeError('expected boolean');
                    return result;
                  }
                  if (result == null) return;
                  return stringify(result);
                })(globalThis, Reflect.apply, JSON.parse, JSON.stringify)
                """);
            var ntfy = new JsObject(_engine);
            _engine.SetValue("ntfy", ntfy);
            foreach (var (method, permission) in PluginPermissions.Bridge)
                if (!method.StartsWith("storage.", StringComparison.Ordinal) && (permission is null || grants.Contains(permission)))
                    Add(ntfy, method, method);
            if (grants.Contains("storage"))
            {
                var storage = new JsObject(_engine);
                foreach (var key in new[] { "get", "set", "remove" }) Add(storage, key, "storage." + key);
                ntfy.Set("storage", storage);
            }

            _deadline.Begin(Budget);
            try
            {
                _engine.Execute(script);
                _engine.Advanced.ProcessTasks();
            }
            finally { _deadline.End(); }
        }

        internal JsonElement Run(string turn, string hook, string mode, JsonElement arguments)
        {
            _calls = _attempts = 0;
            _turn = turn;
            _remaining = Budget;
            ResumeDeadline();
            try
            {
                JsValue result;
                try { result = _engine.Call(_dispatch, [hook, arguments.GetRawText(), mode]); }
                finally
                {
                    _turn = null;
                    _engine.Advanced.ProcessTasks();
                }
                if (result.IsNull()) throw new MissingHookException();
                if (mode == "condition") return PluginWire.Value(result.AsBoolean());
                if (result.IsUndefined()) return PluginWire.Value<object?>(null);
                if (!result.IsString() || Encoding.UTF8.GetByteCount(result.AsString()) > PluginWire.MaxResult)
                    throw new PluginResultException();
                return Parse(result.AsString());
            }
            finally
            {
                _turn = null;
                _deadline.End();
            }
        }

        private void Add(JsObject target, string name, string method)
            => target.Set(name, new ClrFunction(_engine, name, (_, args) =>
            {
                if (_turn is not { } turn || ++_attempts > PluginWire.MaxCalls) throw Error("Bridge call limit");
                var normalized = new JsValue[method == "storage.set" ? 2 : method == "topics" ? 0 : 1];
                for (var i = 0; i < normalized.Length; i++)
                    normalized[i] = i < args.Length ? args[i] : JsValue.Undefined;
                if (method == "storage.set" && normalized[1].IsUndefined()) throw Error("Storage values must be JSON");
                var items = new JsonElement?[normalized.Length];
                for (var i = 0; i < normalized.Length; i++)
                {
                    if (normalized[i].IsUndefined()) continue;
                    var json = _engine.Call(_stringify, [normalized[i]]);
                    if (!json.IsString() || Encoding.UTF8.GetByteCount(json.AsString()) > 2 * 1024 * 1024)
                        throw Error("Invalid bridge argument");
                    try { items[i] = Parse(json.AsString()); }
                    catch (PluginResultException) { throw Error("Invalid bridge argument"); }
                }
                var seq = ++_calls;
                _deadline.Check();
                _remaining -= Stopwatch.GetElapsedTime(_resumed);
                _deadline.End();
                JsonElement reply;
                try
                {
                    PluginWire.Write(_output, new { type = "call", turn, seq, method, args = items });
                    reply = PluginWire.Read(_input) ?? throw new EndOfStreamException();
                }
                finally { ResumeDeadline(); }
                if (!reply.Fields("type", "turn", "seq", "ok", "value") || reply.Field("type").Text() != "reply"
                    || reply.Field("turn").Text() != turn
                    || reply.Field("seq").Number() != seq || reply.Field("ok").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("Invalid bridge reply");
                _deadline.Check();
                if (!reply.Field("ok").GetBoolean()) throw Error("Permission denied or invalid request");
                var value = reply.Field("value");
                return value.ValueKind == JsonValueKind.Undefined ? JsValue.Undefined : _engine.Call(_parse, [value.GetRawText()]);
            }));

        private void ResumeDeadline()
        {
            if (_remaining <= TimeSpan.Zero) throw new TimeoutException();
            _resumed = Stopwatch.GetTimestamp();
            _deadline.Begin(_remaining);
        }

        private JavaScriptException Error(string message) => new(_engine.Intrinsics.Error, message);

        private static JsonElement Parse(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = PluginWire.Options.MaxDepth - 3 });
                PluginWire.ValidateJson(doc.RootElement);
                return doc.RootElement.Clone();
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { throw new PluginResultException(); }
        }
    }
}

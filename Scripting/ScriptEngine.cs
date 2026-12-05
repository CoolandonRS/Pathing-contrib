using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using BhModule.Community.Pathing.Scripting.Extensions;
using Blish_HUD;
using Blish_HUD.Debug;
using Humanizer;
using Microsoft.Xna.Framework;
using Neo.IronLua;
using TmfLib;

namespace BhModule.Community.Pathing.Scripting; 

public class ScriptEngine {

    private static readonly Logger Logger = Logger.GetLogger<ScriptEngine>();

    internal PathingModule Module { get; }

    private Lua _lua;

    public PathingGlobal Global { get; private set; }

    private LuaCompileOptions _debugCompileOptions;
    private TraceLineDebugger _stackTraceDebugger;

    private readonly CompiledChunkCache _chunkCache = new();

    public SafeList<ScriptState> Scripts { get; } = new();

    private readonly RingBuffer<TimeSpan> _frameExecutionTime   = new(10);
    private          TimeSpan             _currentFrameDuration = TimeSpan.Zero;

    public TimeSpan FrameExecutionTime {
        get {
            TimeSpan[] frameTimes = _frameExecutionTime.InternalBuffer.ToArray();
            var averageFrameTime = TimeSpan.Zero;

            foreach (var frameTime in frameTimes) {
                averageFrameTime += frameTime;
            }

            return averageFrameTime.Divide(frameTimes.Length);
        }
    }

    public readonly SafeList<ScriptMessage> OutputMessages = new();

    public ScriptEngine(PathingModule module) {
        this.Module = module;

        LuaType.RegisterTypeExtension(typeof(StandardMarkerScriptExtensions));
        LuaType.RegisterTypeExtension(typeof(StandardTrailScriptExtensions));
        LuaType.RegisterTypeExtension(typeof(PathingCategoryScriptExtensions));
        LuaType.RegisterTypeExtension(typeof(GuidExtensions));

        this.Module.Settings.ScriptsConsoleEnabled.SettingChanged += ScriptsConsoleEnabledOnSettingChanged;
    }

    private void ScriptsConsoleEnabledOnSettingChanged(object sender, ValueChangedEventArgs<bool> e) {
        ResetCompiler();
    }

    private void ResetCompiler() {
        _chunkCache.Clear();

        if (_lua != null) {
            _stackTraceDebugger  = new TraceLineDebugger();
            _debugCompileOptions = new LuaCompileOptions() { DebugEngine = _stackTraceDebugger };
        }
    }

    private void BuildEnv() {
        if (_lua == null) {
            _lua                 = new Lua(LuaIntegerType.Int32, LuaFloatType.Float);
            _stackTraceDebugger  = new TraceLineDebugger();
            _debugCompileOptions = new LuaCompileOptions() { DebugEngine = _stackTraceDebugger };
        }

        StandardMarkerScriptExtensions.SetPackInitiator(this.Module.PackInitiator);
        StandardTrailScriptExtensions.SetPackInitiator(this.Module.PackInitiator);
        PathingCategoryScriptExtensions.SetPackInitiator(this.Module.PackInitiator);

        this.Global = _lua.CreateEnvironment<PathingGlobal>();
        this.Global.ScriptEngine = this;

        PushMessage($"Loaded new environment.", ScriptMessageLogLevel.System);
    }

    public void PushMessage(string message, ScriptMessageLogLevel logLevel = ScriptMessageLogLevel.Info, DateTime? timestamp = null, string source = null) {
        timestamp ??= DateTime.UtcNow;

        if (logLevel == ScriptMessageLogLevel.System && source == null) {
            source = "system";
        }

        OutputMessages.Add(new ScriptMessage(message, source ?? _stackTraceDebugger.LastFrameSource ?? "unknown", timestamp.Value, logLevel));
    }

    private void PublishException(LuaException ex) {
        int    sourceLine = ex.Line;
        string source     = ex.FileName ?? ex.Source;

        switch (ex.Source) {
            case "Anonymously Hosted DynamicMethods Assembly":
            case "Neo.Lua":
                source     = _stackTraceDebugger.LastFrameSource;
                sourceLine = _stackTraceDebugger.LastFrameLine;
                break;
        }

        string message = string.IsNullOrEmpty(ex.FileName)
                             ? $"{ex.Message.TrimEnd('.')} during execution on or around line {sourceLine} in '{_stackTraceDebugger.LastFrameScope}'."
                             : $"{ex.Message.TrimEnd('.')} on or around line {sourceLine} column {ex.Column}.";

        switch (ex) {
            case LuaParseException lpe:
                PushMessage(message, ScriptMessageLogLevel.Error, source: source);
                break;
            case LuaRuntimeException lre:
                PushMessage(message, ScriptMessageLogLevel.Error, source: source);
                break;
        }
    }

    public (LuaResult Result, bool Success) WrapScriptCall(Func<LuaResult> scriptCallDelegate) {
        var runClock = Stopwatch.StartNew();

        LuaResult result = null;
        bool success = true;

        try {
            result = scriptCallDelegate();
        } catch (LuaRuntimeException ex) {
            success = false;
            PublishException(ex);
        } catch (TargetInvocationException ex) when (ex.InnerException is LuaRuntimeException lre) {
            success = false;
            PublishException(lre);
        } catch (Exception ex) {
            success = false;
            PushMessage(ex.Message, ScriptMessageLogLevel.Error);

            // PublishException(ex); can't do this because it's not a LuaException
        }

        _currentFrameDuration += runClock.Elapsed;

        return (result, success);
    }

    public LuaResult CallFunction(string funcName, params object[] args) {
        return WrapScriptCall(() => this.Global.CallMemberDirect(funcName, args, true, false, true, true)).Result;
    }

    public LuaResult CallFunction(string funcName, IEnumerable<object> args) {
        return CallFunction(funcName, args.ToArray());
    }

    private readonly HashSet<IPackResourceManager> _cancelledMapScripts = new();

    public static string GetMapScriptName(int mapId) => $"map{mapId}.lua";

    internal void CancelMapScript(IPackResourceManager resourceManager) {
        lock (_cancelledMapScripts) {
            _cancelledMapScripts.Add(resourceManager);
        }
    }

    public async Task<LuaChunk> LoadMapScript(int mapId, IPackResourceManager resourceManager, string scriptPackSource, bool packScriptFailed) {
        string scriptName = GetMapScriptName(mapId);

        if (!resourceManager.ResourceExists(scriptName)) {
            return null;
        }

        bool cancelled;
        lock (_cancelledMapScripts) {
            cancelled = _cancelledMapScripts.Contains(resourceManager);
        }

        if (cancelled) {
            PushMessage($"{scriptPackSource ?? ""}/{scriptName} skipped: cancelled with Pack:CancelMapScript().", ScriptMessageLogLevel.System);
            return null;
        }

        if (packScriptFailed) {
            PushMessage($"{scriptPackSource ?? ""}/{scriptName} skipped because pack.lua failed to load.", ScriptMessageLogLevel.Warn, source: "system");
            return null;
        }

        return await LoadScript(scriptName, resourceManager, scriptPackSource).ConfigureAwait(false);
    }

    public async Task<LuaChunk> LoadScript(string scriptName, IPackResourceManager resourceManager, string scriptPackSource = null) {
        if (!resourceManager.ResourceExists(scriptName)) {
            if (scriptName != "pack.lua") {
                Logger.Warn($"Attempted to load script '{scriptName}', but it could not be found.");
            }

            return null;
        }

        try {
            var readClock    = Stopwatch.StartNew();
            var scriptStream = await resourceManager.LoadResourceStreamAsync(scriptName).ConfigureAwait(false);

            using (var scriptReader = new StreamReader(scriptStream)) {
                string scriptSource = await scriptReader.ReadToEndAsync().ConfigureAwait(false);
                var    readTime     = readClock.Elapsed;

                var cos = Module.Settings.ScriptsEnabled.Value && Module.Settings.ScriptsConsoleEnabled.Value
                        ? _debugCompileOptions
                        : null;

                var chunk = _chunkCache.GetOrCompile(
                    _lua,
                    resourceManager,
                    scriptName,
                    scriptSource,
                    cos,
                    out bool     fromCache,
                    out TimeSpan compileTime,
                    new KeyValuePair<string, Type>("Pack", typeof(PackContext)));

                var newScript = new ScriptState(chunk) {
                    ReadTime    = readTime,
                    CompileTime = compileTime,
                    FromCache   = fromCache
                };
                newScript.Run(this.Global, new PackContext(this, resourceManager));
                this.Scripts.Add(newScript);

                string compileInfo = fromCache
                                         ? "cached"
                                         : $"compiled in {compileTime.Humanize(2)}";

                PushMessage($"{scriptPackSource ?? ""}/{newScript.Name}.lua loaded in {newScript.LoadTime.Humanize(2)} ({compileInfo}).", newScript.LoadTime.TotalMilliseconds > 500 ? ScriptMessageLogLevel.Warn : ScriptMessageLogLevel.Info, source: "system");
                Logger.Debug($"Script '{scriptPackSource ?? ""}/{scriptName}' loaded in {newScript.LoadTime.TotalMilliseconds:0.0} ms ({(fromCache ? "cached" : $"compiled in {compileTime.TotalMilliseconds:0.0} ms")}, read {readTime.TotalMilliseconds:0.0} ms).");

                return chunk;
            }
        } catch (LuaException ex) {
            PublishException(ex);
        } catch (Exception ex) {
            Logger.Warn(ex, $"Failed to load script '{scriptName}'.");
        }

        PushMessage($"Failed to load {scriptPackSource ?? ""}/{scriptName}.", ScriptMessageLogLevel.Error);

        return null;
    }

    internal LuaResult EvalScript(string script) {
        try {
            var chunk = _lua.CompileChunk(script, "eval", _debugCompileOptions);

            var scriptResult = WrapScriptCall(() => chunk.Run(this.Global));

            if (scriptResult.Success) {
                return scriptResult.Result;
            }
        } catch (LuaException ex) {
            PublishException(ex);
        } catch (Exception ex) {
            Logger.Warn(ex, $"Failed to eval script.");
        }

        return null;
    }

    public void Update(GameTime gameTime) {
        _frameExecutionTime.PushValue(_currentFrameDuration);
        _currentFrameDuration = TimeSpan.Zero;
        this.Global?.Update(gameTime);
    }

    public void Reset() {
        Scripts.Clear();

        lock (_cancelledMapScripts) {
            _cancelledMapScripts.Clear();
        }

        BuildEnv();
    }

    public void Unload() {
        this.Module.Settings.ScriptsConsoleEnabled.SettingChanged -= ScriptsConsoleEnabledOnSettingChanged;

        Scripts.Clear();
        _chunkCache.Reset();
        _lua?.Dispose();
        _lua = null;
        StandardMarkerScriptExtensions.SetPackInitiator(null);
        StandardTrailScriptExtensions.SetPackInitiator(null);
        PathingCategoryScriptExtensions.SetPackInitiator(null);
    }

}
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Neo.IronLua;

namespace BhModule.Community.Pathing.Scripting {

    public sealed class CompiledChunkCache {

        private readonly struct ChunkKey : IEquatable<ChunkKey> {

            public readonly string            ScriptName;
            public readonly string            Source;
            public readonly LuaCompileOptions Options;

            public ChunkKey(string scriptName, string source, LuaCompileOptions options) {
                this.ScriptName = scriptName;
                this.Source     = source;
                this.Options    = options;
            }

            public bool Equals(ChunkKey other) => ReferenceEquals(this.Options, other.Options)
                                               && string.Equals(this.ScriptName, other.ScriptName, StringComparison.Ordinal)
                                               && string.Equals(this.Source,     other.Source,     StringComparison.Ordinal);

            public override bool Equals(object obj) => obj is ChunkKey other && Equals(other);

            public override int GetHashCode() {
                unchecked {
                    int hash = StringComparer.Ordinal.GetHashCode(this.ScriptName);
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(this.Source);
                    hash = (hash * 397) ^ (this.Options == null ? 0 : RuntimeHelpers.GetHashCode(this.Options));
                    return hash;
                }
            }
        }

        private sealed class PackEntries {
            public readonly Dictionary<ChunkKey, LuaChunk> Chunks = new();
        }

        private readonly object _lock = new();

        private ConditionalWeakTable<object, PackEntries> _packs = new();
        private Lua                                       _lua;

        private long _hits;
        private long _misses;
        private long _compileTicks;

        public long Hits => Interlocked.Read(ref _hits);

        public long Misses => Interlocked.Read(ref _misses);

        public TimeSpan CompileTime => TimeSpan.FromTicks(Interlocked.Read(ref _compileTicks));

        public LuaChunk GetOrCompile(Lua                                 lua,
                                     object                              packKey,
                                     string                              scriptName,
                                     string                              source,
                                     LuaCompileOptions                   options,
                                     out bool                            cacheHit,
                                     out TimeSpan                        compileTime,
                                     params KeyValuePair<string, Type>[] args) {
            if (lua == null) throw new ArgumentNullException(nameof(lua));
            if (packKey == null) throw new ArgumentNullException(nameof(packKey));
            if (scriptName == null) throw new ArgumentNullException(nameof(scriptName));
            if (source == null) throw new ArgumentNullException(nameof(source));

            var key = new ChunkKey(scriptName, source, options);
            PackEntries entries;

            lock (_lock) {
                if (!ReferenceEquals(_lua, lua)) {
                    _packs = new ConditionalWeakTable<object, PackEntries>();
                    _lua   = lua;
                }

                entries = _packs.GetValue(packKey, _ => new PackEntries());

                if (entries.Chunks.TryGetValue(key, out var cached)) {
                    Interlocked.Increment(ref _hits);
                    cacheHit    = true;
                    compileTime = TimeSpan.Zero;
                    return cached;
                }
            }

            var clock = Stopwatch.StartNew();
            var chunk = lua.CompileChunk(source, scriptName, options, args);
            compileTime = clock.Elapsed;

            Interlocked.Increment(ref _misses);
            Interlocked.Add(ref _compileTicks, compileTime.Ticks);

            lock (_lock) {
                if (ReferenceEquals(_lua, lua) && _packs.TryGetValue(packKey, out var current) && ReferenceEquals(current, entries)) {
                    entries.Chunks[key] = chunk;
                }
            }

            cacheHit = false;
            return chunk;
        }

        public void Clear() {
            lock (_lock) {
                _packs = new ConditionalWeakTable<object, PackEntries>();
            }
        }

        public void Reset() {
            lock (_lock) {
                _packs = new ConditionalWeakTable<object, PackEntries>();
                _lua   = null;
            }
        }

    }
}

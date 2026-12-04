using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Collections.Generic;
using HarmonyLib;
using VRage.Plugins;
using VRage.FileSystem;

namespace DistantTerrainRenderFix
{
    public sealed partial class Plugin : IPlugin
    {
        const string Id = "DistantTerrainRenderFix";
        const string SourceHash = "f3117d8ec42afe2c5aca53f1d00959a3fe57cbf5e1e58c432cbca94f4a71cc1f";
        static StringComparison PathComparison { get { return Path.DirectorySeparatorChar == '/' ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase; } }
        static bool NativeLinux { get { return Environment.OSVersion.Platform == PlatformID.Unix && Path.DirectorySeparatorChar == '/' &&
            typeof(object).Assembly.GetName().Name == "System.Private.CoreLib" && Environment.Version.Major == 10 &&
            System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux); } }
        static string Pin(string legacy, string interim)
        {
            return (Environment.OSVersion.Platform == PlatformID.Win32NT || NativeLinux) && Environment.Version.Major == 10
                && typeof(object).Assembly.GetName().Name == "System.Private.CoreLib" ? interim : legacy;
        }

        static readonly string[] MaterialNames =
        {
            "TriplanarSingle",
            "TriplanarMulti",
            "TriplanarDebris"
        };
        // Indexed by MaterialNames on both file-based compiler paths.
        static readonly string[] MaterialHashes =
        {
            "ca20055f133673cb24a4945ca5754e4babb99f97cc3fa487b8a35ff9352b50fb",
            "9ffcbeb7992e9592c9053334a7f495f78205011f97eed998387d8af1785b6541",
            "4b0384e681003d6560a4645f57bce68606b9f05bb18e061aeee93f7409040509"
        };

        static string ShaderText(byte[] bytes)
        {
            return Encoding.UTF8.GetString(bytes).TrimStart('\ufeff');
        }

        static string InlineTemplate(string vertex, Variant v)
        {
            return vertex.Replace("#include <Geometry/VertexTemplateBase.hlsli>", v.Prepared.Value);
        }

        sealed class Variant
        {
            internal readonly string Path;
            internal readonly string[] MaterialPaths;
            internal readonly PropertyInfo Target;
            internal readonly Lazy<string> Prepared;
            internal readonly byte[] Bytes, OriginalBytes;
            internal Variant(string path, string materials, byte[] bytes, byte[] originalBytes, PropertyInfo target)
            {
                Path = path;
                Bytes = bytes;
                OriginalBytes = originalBytes;
                Target = target;
                Prepared = new Lazy<string>(() => ShaderText(bytes)
                    .Replace("\"VertexMergeInstancing.hlsli\"", "<Geometry/VertexMergeInstancing.hlsli>")
                    .Replace("\"AlphamaskViews.hlsli\"", "<Geometry/AlphamaskViews.hlsli>"));
                MaterialPaths = Array.ConvertAll(MaterialNames, n => System.IO.Path.Combine(materials, n));
            }
        }

        sealed class Source : MemoryStream
        {
            internal readonly FileStream Original;
            internal Source(FileStream o, byte[] b) : base(b, false)
            {
                Original = o;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    Original.Dispose();
                base.Dispose(disposing);
            }
        }

        static volatile Variant active;
        readonly List<KeyValuePair<MethodInfo, MethodInfo>> installed = new List<KeyValuePair<MethodInfo, MethodInfo>>();
        Harmony harmony;
        static void Log(string s)
        {
            var log = VRage.Utils.MyLog.Default;
            if (log != null)
                log.WriteLine("[Distant Terrain Render Fix] " + s);
        }

        static string Material(string path, Variant v)
        {
            if (v == null || path == null)
                return null;
            for (int i = 0; i < MaterialNames.Length; i++)
                if (string.Equals(path, v.MaterialPaths[i], PathComparison))
                    return MaterialNames[i];
            return null;
        }

        public void Init(object gameInstance)
        {
            lock (gate) Initialize();
        }

        void Initialize()
        {
            if (harmony != null)
                return;
            try
            {
                if (!NativeLinux && Environment.OSVersion.Platform != PlatformID.Win32NT) throw new NotSupportedException("unsupported platform");
                var client = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(x => x.GetName().Name == "SpaceEngineers");
                if (client == null) throw new NotSupportedException("not SE1 client");
                var bin = Path.GetDirectoryName(NativeLinux ? client.Location : typeof(VRageRender.MyRenderProxy).Assembly.Location);
                if (!Environment.Is64BitProcess || !File.Exists(Path.Combine(bin, "SpaceEngineers.exe")))
                    throw new NotSupportedException("not SE1 client");
                var r = Assembly.Load("VRage.Render11");
                var methods = Contract.Targets(r);
                MethodInfo linuxRead = null;
                if (NativeLinux)
                {
                    // Preserve the exact staged renderer pins as well as the desktop graph.
                    string[] pins = { "bbe44b1b77bd57e0355f7c5670f79b132216b398f2410bb5342c72c025fb9d4f", "25c803d093d4474062b1d248ca1466c39398a3c34b95eb8a8d9fbd5dd5d48b31", "0f24b74c712b9413d1c5314a554fb87c5faa28dc2a36c112f5516c67a6e00b3e" };
                    if (!methods.Select(m => Contract.Fingerprint(m)).SequenceEqual(pins)) throw new NotSupportedException("unknown Linux renderer");
                    Contract.CheckRenderer(r, methods, ValidateLinux(methods[1], out linuxRead));
                }
                else Contract.Renderer(r, methods);

                string root = MyFileSystem.IsInitialized ? MyFileSystem.ShadersBasePath : null;
                if (string.IsNullOrEmpty(root))
                    root = Path.Combine(bin, "..", "Content");
                string geom = Path.GetFullPath(Path.Combine(root, "Shaders", "Geometry"));
                string path = Path.Combine(geom, "VertexTemplateBase.hlsli");
                byte[] raw = File.ReadAllBytes(path);
                if (NativeLinux && Contract.Hash(raw) != SourceHash) throw new NotSupportedException("unknown Linux vertex template");
                var bytes = VertexTemplate.Edit(raw);
                var v = new Variant(path, Path.Combine(geom, "Materials"), bytes, raw, methods[1].DeclaringType.GetProperty("Target", BindingFlags.Public | BindingFlags.Static));
                if (!Desktop(v)) throw new NotSupportedException("not desktop shader target");
                harmony = new Harmony(Id);
                if (NativeLinux) Install(linuxRead, transpiler: H("LinuxIL"));
                else
                {
                    Install(methods[1], H("EnterCompile"), transpiler: H("CacheIL"), finalizer: H("LeaveCompile"));
                    Install(methods[0], H("Parent"), H("Substitute"));
                }
                active = v;
                Log(NativeLinux ? "LinuxCompat source hook installed; Prism status separate" : "stock renderer hook installed; Prism status is separate");
                Watch();
            }
            catch (Exception e)
            {
                Dispose();
                Log("inactive: " + (e is NotSupportedException ? e.Message : e.GetType().Name));
            }
        }

        static HarmonyMethod H(string n)
        {
            return new HarmonyMethod(typeof(Plugin), n);
        }

        // A running Compile keeps its wrapper (including the Store guard) even
        // when Dispose unpatches future calls. No lock spans a renderer callback.
        sealed class CompileFrame
        {
            internal readonly CompileFrame Previous;
            internal readonly Variant Owner;
            internal bool Cold;
            internal int KeyEdits, BytecodeEdits;
            internal CompileFrame(CompileFrame previous, Variant owner) { Previous = previous; Owner = owner; }
        }
        [ThreadStatic] static CompileFrame frame;
        static void EnterCompile(out CompileFrame __state)
        {
            frame = __state = new CompileFrame(frame, active);
        }
        static void LeaveCompile(CompileFrame __state)
        {
            if (__state != null) frame = __state.Previous;
        }
        static string FinishKey(string text)
        {
            frame.Cold = true;
            // Do not reuse candidate entries written by the old split-read hook.
            return text == null || frame.KeyEdits == 0 ? text : text + "\n// DTRF coherent cache 1";
        }
        static bool CanStore()
        {
            return frame.KeyEdits == frame.BytecodeEdits && frame.KeyEdits <= 1;
        }
        static IEnumerable<CodeInstruction> CacheIL(IEnumerable<CodeInstruction> code, ILGenerator generator)
        {
            int keys = 0, stores = 0;
            foreach (var instruction in code)
            {
                var call = instruction.operand as MethodInfo;
                if (instruction.opcode == OpCodes.Call && call != null && call.Name == "Store" &&
                    call.DeclaringType.FullName == "VRage.Render11.Shader.MyShaderCache")
                {
                    // The verified graph has the four Store arguments on the stack.
                    // Skip only publication; leave the stock return and finally intact.
                    var store = generator.DefineLabel();
                    var done = generator.DefineLabel();
                    var test = CodeInstruction.Call(typeof(Plugin), "CanStore");
                    test.labels.AddRange(instruction.labels); instruction.labels.Clear();
                    yield return test;
                    yield return new CodeInstruction(OpCodes.Brtrue, store);
                    for (int i = 0; i < 4; i++) yield return new CodeInstruction(OpCodes.Pop);
                    yield return new CodeInstruction(OpCodes.Br, done);
                    instruction.labels.Add(store); yield return instruction;
                    var resume = new CodeInstruction(OpCodes.Nop); resume.labels.Add(done); yield return resume;
                    stores++;
                }
                else
                {
                    yield return instruction;
                    if (instruction.opcode == OpCodes.Call && call != null && call.Name == "PreprocessShader" &&
                        call.DeclaringType.FullName == "VRageRender.MyShaderCompiler")
                    {
                        yield return CodeInstruction.Call(typeof(Plugin), "FinishKey"); keys++;
                    }
                }
            }
            if (keys != 1 || stores != 1) throw new NotSupportedException("unknown cache callsites");
        }

        static void Parent(ref Stream __2)
        {
            var w = __2 as Source;
            if (w != null)
                __2 = w.Original;
        }

        static void Substitute(string ___m_basePath, ref Stream __result)
        {
            var f = __result as FileStream;
            var v = active;
            var request = frame;
            if (request == null || request.Owner != v || (request.Cold && request.KeyEdits == 0) ||
                f == null || v == null || !string.Equals(f.Name, v.Path, PathComparison))
                return;
            string mat = Material(___m_basePath, v);
            if (mat == null || !Desktop(v) || !MatchesSnapshot(f, v.OriginalBytes))
                return;
            __result = new Source(f, v.Bytes);
            if (request.Cold) request.BytecodeEdits++; else request.KeyEdits++;
        }

        static bool Desktop(Variant v)
        {
            // Exactly the two desktop states observed before/after renderer init.
            int target = Convert.ToInt32(v.Target.GetValue(null, null));
            return target == 0 || target == 1;
        }

        // Check the returned file handle, not a second path lookup. Never serve a
        // previously reviewed template over different bytes at the same filename.
        static bool MatchesSnapshot(FileStream file, byte[] snapshot)
        {
            if (file.GetType() != typeof(FileStream) || !file.CanRead || !file.CanSeek || file.Position != 0 || file.Length != snapshot.Length)
                return false;
            var chunk = new byte[4096];
            try
            {
                for (int offset = 0; offset < snapshot.Length;)
                {
                    int n = file.Read(chunk, 0, Math.Min(chunk.Length, snapshot.Length - offset));
                    if (n == 0) return false;
                    for (int i = 0; i < n; i++)
                        if (chunk[i] != snapshot[offset + i]) return false;
                    offset += n;
                }
                return true;
            }
            finally { file.Position = 0; }
        }

        public void Update()
        {
        }

        void Install(MethodInfo target, HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod transpiler = null, HarmonyMethod finalizer = null)
        {
            int start = installed.Count;
            foreach (var hook in new[] { prefix, postfix, transpiler, finalizer })
                if (hook != null) installed.Add(new KeyValuePair<MethodInfo, MethodInfo>(target, hook.method));
            try { harmony.Patch(target, prefix, postfix, transpiler, finalizer); }
            catch { ReleaseFrom(start); throw; }
        }

        void ReleaseFrom(int start)
        {
            for (int i = installed.Count - 1; i >= start; i--)
            {
                var hook = installed[i];
                try
                {
                    var info = Harmony.GetPatchInfo(hook.Key);
                    if (info != null)
                    {
                        var patches = info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).ToArray();
                        if (!patches.Any(p => p.owner == Id && Equals(p.PatchMethod, hook.Value)))
                        { installed.RemoveAt(i); continue; }
                        if (!patches.Any(p => p.owner != Id && Equals(p.PatchMethod, hook.Value)))
                            harmony.Unpatch(hook.Key, hook.Value);
                        else if (patches.Where(p => p.owner == Id).All(p => installed.Skip(start).Any(k => Equals(k.Key, hook.Key) && Equals(k.Value, p.PatchMethod))))
                            harmony.Unpatch(hook.Key, HarmonyPatchType.All, Id);
                        else throw new InvalidOperationException("ambiguous patch ownership");
                    }
                    installed.RemoveAt(i);
                }
                catch (Exception e) { Log("cleanup pending for " + hook.Key.Name + ": " + e.GetBaseException().Message); }
            }
        }

        public void Dispose()
        {
            lock (gate) Release();
        }

        void Release()
        {
            if (harmony == null) return;
            Unwatch();
            active = null;
            ReleaseFrom(0);
            if (installed.Count == 0) harmony = null;
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Reflection;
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
        static readonly string[] Pins =
        {
            "6f81ac35bfb6bf03a62f8a0eb38a1b627bf8aa796e91d28b6edf6729f30ff774",
            "cad07d0797a6be2e482a445c92fd138a91f321b53918c857188e7424a897c5b6",
            "60116f7adfd62fd137c1749a0874ee535542b11587d0e184e848563ef42bdc9d",
        };
        static readonly string[] MaterialNames =
        {
            "TriplanarSingle",
            "TriplanarMulti",
            "TriplanarDebris"
        };
        sealed class Variant
        {
            internal readonly string Path, Materials;
            internal readonly string[] MaterialPaths;
            internal readonly byte[] Bytes;
            internal Variant(string path, string materials, byte[] bytes)
            {
                Path = path;
                Materials = materials;
                Bytes = bytes;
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
        readonly List<MethodInfo> installed = new List<MethodInfo>();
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
                if (string.Equals(path, v.MaterialPaths[i], StringComparison.OrdinalIgnoreCase))
                    return MaterialNames[i];
            return null;
        }

        public void Init(object gameInstance)
        {
            if (harmony != null)
                return;
            try
            {
                var bin = Path.GetDirectoryName(typeof(VRageRender.MyRenderProxy).Assembly.Location);
                if (!Environment.Is64BitProcess || !File.Exists(Path.Combine(bin, "SpaceEngineers.exe")) || !AppDomain.CurrentDomain.GetAssemblies().Any(x => x.GetName().Name == "SpaceEngineers"))
                    throw new NotSupportedException("not SE1 client");
                var r = Assembly.Load("VRage.Render11");
                var methods = Contract.Targets(r);
                for (int i = 0; i < methods.Length; i++)
                {
                    var method = methods[i];
                    if (method == null || Contract.Fingerprint(method) != Pins[i])
                        throw new NotSupportedException("unrecognized renderer contract");
                }
                if (Harmony.GetPatchInfo(methods[0])?.Owners.Any() == true)
                    throw new NotSupportedException("essential patch conflict: Open");

                string root = MyFileSystem.IsInitialized ? MyFileSystem.ShadersBasePath : null;
                if (string.IsNullOrEmpty(root))
                    root = Path.Combine(bin, "..", "Content");
                string geom = Path.GetFullPath(Path.Combine(root, @"Shaders\Geometry"));
                string path = Path.Combine(geom, "VertexTemplateBase.hlsli");
                byte[] raw = File.ReadAllBytes(path);
                if (Contract.Hash(raw) != SourceHash)
                    throw new NotSupportedException("unknown vertex template");
                // Byte boundary immediately after the assignment in the SHA-256-pinned template.
                const int insertAt = 12993;
                var patch = Encoding.UTF8.GetBytes("\n\t\tspherizeScale *= 0.00f;");
                var bytes = new byte[raw.Length + patch.Length];
                Buffer.BlockCopy(raw, 0, bytes, 0, insertAt);
                Buffer.BlockCopy(patch, 0, bytes, insertAt, patch.Length);
                Buffer.BlockCopy(raw, insertAt, bytes, insertAt + patch.Length, raw.Length - insertAt);
                var v = new Variant(path, Path.Combine(geom, "Materials"), bytes);
                harmony = new Harmony(Id);
                installed.Add(methods[0]);
                harmony.Patch(methods[0], H("Parent"), H("Substitute"));
                active = v;
                Watch();
                Log("armed; method/source contracts matched");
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

        static void Parent(ref Stream parentStream)
        {
            var w = parentStream as Source;
            if (w != null)
                parentStream = w.Original;
        }

        static void Substitute(string ___m_basePath, ref Stream __result)
        {
            var f = __result as FileStream;
            var v = active;
            if (f == null || v == null || !string.Equals(f.Name, v.Path, StringComparison.OrdinalIgnoreCase))
                return;
            string mat = Material(___m_basePath, v);
            if (mat == null)
                return;
            __result = new Source(f, v.Bytes);
        }

        public void Update()
        {
        }

        public void Dispose()
        {
            if (harmony == null)
                return;
            Unwatch();
            active = null;
            foreach (var m in installed)
                harmony.Unpatch(m, HarmonyPatchType.All, Id);
            installed.Clear();
            harmony = null;
        }
    }
}

using System;
using System.Linq;
using System.IO;
using System.Text;
using System.Reflection;
using System.Reflection.Emit;
using System.Collections.Generic;
using SharpDX.Direct3D;
using HarmonyLib;

namespace DistantTerrainRenderFix
{
    public sealed partial class Plugin
    {
        readonly object gate = new object ();
        bool watching;
        readonly HashSet<Assembly> checkedSet = new HashSet<Assembly>();
        void Watch()
        {
            lock (gate)
            {
                watching = true;
                AppDomain.CurrentDomain.AssemblyLoad += Loaded;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    Consider(a);
            }
        }

        void Loaded(object sender, AssemblyLoadEventArgs e)
        {
            lock (gate)
            {
                if (watching)
                    Consider(e.LoadedAssembly);
            }
        }

        void Unwatch()
        {
            lock (gate)
            {
                watching = false;
                AppDomain.CurrentDomain.AssemblyLoad -= Loaded;
                checkedSet.Clear();
            }
        }

        void Consider(Assembly a)
        {
            try
            {
                if (a.IsDynamic)
                    return;
                var t = a.GetType("Prism.Common.FileShaderCompiler", false);
                if (t == null || !checkedSet.Add(a))
                    return;
                MethodInfo compiler = null;
                foreach (var pair in new[]
                {
                    new[]
                    {
                        "CompileVertexBytecode",
                        Pin("b6c4579ce38692d9241f1d181a7559cb2634e6ce6edb44a8d71bc921801f3473",
                            "c67e3884602ceeb21789bec2c479c4f4a755fc55fd67a0d8d1071ca84b1e89f3")
                    },
                    new[]
                    {
                        "CompileBytecodeInternal",
                        Pin("6ead8ac50e04adebab6a878ef360589ff65142d5c265dbdd152f15c6cd3b8791",
                            "ac05b278e2dceed6184313dd777e7443e68df36c14a118212cc08c0e60f93d3e")
                    },
                    new[]
                    {
                        "TryLoadCachedBytecode",
                        Pin("4f6bf74e129f5102bd0f8ae7a4f6f592c2eaa7e83e656d89aedc2a55a57f5124",
                            "921761d18b4d8e4d99b34a2f92f7d99df4731d02aaa5aceff66b104ac3a83ed6")
                    },
                    new[]
                    {
                        "CacheBytecode",
                        Pin("2e3256acb494fb625f5921de91584fa7c8ac089544e320bb448f900ca72311e1",
                            "e3ea9f0ec1b694b95c59f7ca56cb70b4f6f3176dad54a99836362604ffd2c46f")
                    },
                    new[]
                    {
                        "Open",
                        Pin("74592222f6d0b690f6be7c1fae60d8adc557b2bb5b72be56edcd3f0a6d3f732c",
                            "e0a160d2e956feac5a2fbb83c387be55ebf9e15e78cca96d48aef8b3f2a0aaa6")
                    }
                }

                )
                {
                    var m = (pair[0] == "Open" ? t.GetNestedType("FileIncludeHandler", BindingFlags.NonPublic) : t).GetMethod(pair[0], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                    if (m == null || Contract.Fingerprint(m, true) != pair[1] || Harmony.GetPatchInfo(m)?.Owners.Any() == true)
                        throw new NotSupportedException(pair[0]);
                    if (pair[0] == "CompileBytecodeInternal")
                        compiler = m;
                }

                harmony.Patch(compiler, transpiler: H("PrismIL"));
                installed.Add(compiler);
                Log("Prism compiler contract armed");
            }
            catch (Exception e)
            {
                Log("Prism compiler inactive: " + e.GetBaseException().Message);
            }
        }

        static IEnumerable<CodeInstruction> PrismIL(IEnumerable<CodeInstruction> input, MethodBase original)
        {
            var il = input.ToList();
            var read = typeof(StreamReader).GetMethod("ReadToEnd", Type.EmptyTypes);
            var i = il.FindIndex(x => (x.operand is MethodInfo && ((MethodInfo)x.operand).GetBaseDefinition() == read.GetBaseDefinition()));
            if (i < 0 || il.Count(x => (x.operand is MethodInfo && ((MethodInfo)x.operand).GetBaseDefinition() == read.GetBaseDefinition())) != 1)
                throw new NotSupportedException("read anchor");
            il.InsertRange(i + 1, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, original.DeclaringType.GetField("_gameShaderBasePath", BindingFlags.Instance | BindingFlags.NonPublic)), new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldarg_3), new CodeInstruction(OpCodes.Ldarg_S, (byte)4), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Plugin), "PrismSource")) });
            return il;
        }

        static bool Reviewed(string hash, string lf, string crlf)
        {
            return hash == lf || hash == crlf;
        }

        static string PrismSource(string src, string gameRoot, string id, string entry, string profile, ShaderMacro[] defs)
        {
            var v = active;
            if (v == null || profile != "vs_5_0" || entry != "vs" || defs == null || id == null)
                return src;
            try
            {
                if (!Path.IsPathRooted(id) || Path.GetFileName(id) != "vs.hlsl" || Path.GetFileName(Path.GetDirectoryName(id)) != "Pipeline" || !string.Equals(Path.GetFullPath(Path.Combine(gameRoot, "Geometry", "VertexTemplateBase.hlsli")), v.Path, StringComparison.OrdinalIgnoreCase))
                    return src;
                var mats = defs.Where(m => m.Name != null && m.Name.StartsWith("MATERIAL_", StringComparison.Ordinal)).ToArray();
                if (mats.Length != 1 || defs.Any(m => m.Name == null || m.Name.StartsWith("TECHNIQUE_", StringComparison.Ordinal)) || defs.Count(m => m.Name == "RENDERING_PASS" && m.Definition == "0") != 1 || defs.Count(m => m.Name == "RENDERING_PASS") != 1 || defs.Count(m => m.Name == "USE_VOXEL_DATA") != 1)
                    return src;
                int j = Array.FindIndex(MaterialNames, n => mats[0].Name == "MATERIAL_" + n.ToUpperInvariant());
                if (j < 0)
                    return src;
                const string vsLf = "5012e8da01c7c0b1dfeb08fc744c6a0e607f5164c5d1721b744d22a3737f1492", vsCrlf = "55ba76e6293977eadddcb5eab662b4b796deacaee91cf6373d2bd52cda285745";
                if (!Reviewed(Contract.Hash(Encoding.UTF8.GetBytes(src)), vsLf, vsCrlf) || !Reviewed(Contract.Hash(File.ReadAllBytes(id)), vsLf, vsCrlf))
                    return src;
                string helper = Path.Combine(Path.GetDirectoryName(id), "material_defines.hlsli");
                if (!Reviewed(Contract.Hash(File.ReadAllBytes(helper)), "789a273deac0789ecf35c3e9e962fb8e5ab466167400ebb7fa0b86558c7a2e65", "0d2f82c272d0e922c0f5c4cfde2ab67babe602067d6a748aef54b7a524a458d3"))
                    return src;
                string mat = MaterialNames[j], dir = "Geometry/Materials/" + mat + "/";
                var data = File.ReadAllBytes(Path.Combine(v.Materials, mat, "Vertex.hlsl"));
                if (Contract.Hash(data) != new[]
                {
                    "ca20055f133673cb24a4945ca5754e4babb99f97cc3fa487b8a35ff9352b50fb",
                    "9ffcbeb7992e9592c9053334a7f495f78205011f97eed998387d8af1785b6541",
                    "4b0384e681003d6560a4645f57bce68606b9f05bb18e061aeee93f7409040509"
                }[j] || Contract.Hash(File.ReadAllBytes(v.Path)) != SourceHash)
                    return src;
                string template = Encoding.UTF8.GetString(v.Bytes).TrimStart('\ufeff').Replace("\"VertexMergeInstancing.hlsli\"", "<Geometry/VertexMergeInstancing.hlsli>").Replace("\"AlphamaskViews.hlsli\"", "<Geometry/AlphamaskViews.hlsli>");
                string vertex = Encoding.UTF8.GetString(data).TrimStart('\ufeff').Replace("\"Declarations.hlsli\"", "<" + dir + "Declarations.hlsli>").Replace("#include <Geometry/VertexTemplateBase.hlsli>", template);
                return src.Replace("#include <" + dir + "Vertex.hlsl>", vertex);
            }
            catch (Exception)
            {
                return src;
            }
        }
    }
}

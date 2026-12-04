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
                var compiler = Unpatched(t, "CompileBytecodeInternal");
                VerifyVertexForwarder(Unpatched(t, "CompileVertexBytecode"), compiler);
                // The cache key and cold compile must consume the same root read.
                // Admit the reviewed cached and uncached flows, not a second read or
                // a lookalike method that happens to call ReadToEnd somewhere.
                var flow = Contract.PrismFlow(compiler);
                bool cached = flow == Pin("6ead8ac50e04adebab6a878ef360589ff65142d5c265dbdd152f15c6cd3b8791",
                    "ac05b278e2dceed6184313dd777e7443e68df36c14a118212cc08c0e60f93d3e");
                if (!cached && flow != Pin("8f81f6b268de9f4612fd565784c8d658447ccd4c2023820f49257a0a5ed6c533", "e9cbaaeaa4170c0d31d7bdef65b41d8c1d00c2ea6242b76c90ffda97387466f7"))
                    throw new NotSupportedException("unrecognized root-source/cache flow");
                if (cached)
                {
                    CheckHelper(t, "TryLoadCachedBytecode", Pin("4f6bf74e129f5102bd0f8ae7a4f6f592c2eaa7e83e656d89aedc2a55a57f5124", "921761d18b4d8e4d99b34a2f92f7d99df4731d02aaa5aceff66b104ac3a83ed6"));
                    CheckHelper(t, "CacheBytecode", Pin("2e3256acb494fb625f5921de91584fa7c8ac089544e320bb448f900ca72311e1", "e3ea9f0ec1b694b95c59f7ca56cb70b4f6f3176dad54a99836362604ffd2c46f"));
                }
                CheckHelper(t.GetNestedType("FileIncludeHandler", BindingFlags.NonPublic), "Open",
                    Pin("74592222f6d0b690f6be7c1fae60d8adc557b2bb5b72be56edcd3f0a6d3f732c", "e0a160d2e956feac5a2fbb83c387be55ebf9e15e78cca96d48aef8b3f2a0aaa6"));
                Install(compiler, transpiler: H("PrismIL"));
                Log("Prism compiler hook installed; shader inputs checked per compile");
            }
            catch (Exception e)
            {
                Log("Prism compiler inactive: " + e.GetBaseException().Message);
            }
        }

        static MethodInfo Unpatched(Type t, string name)
        {
            var m = t?.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            if (m == null || Harmony.GetPatchInfo(m)?.Owners.Any() == true)
                throw new NotSupportedException("missing or patched: " + name);
            return m;
        }

        static void CheckHelper(Type t, string name, string pin)
        {
            if (Contract.Fingerprint(Unpatched(t, name), true) != pin)
                throw new NotSupportedException(name);
        }

        static void VerifyVertexForwarder(MethodInfo wrapper, MethodInfo target)
        {
            var il = PatchProcessor.GetOriginalInstructions(wrapper);
            // An optional null-id precondition cannot redirect a valid vertex compile.
            // Its only branch must enter the forwarding sequence at its first load.
            if (il.Count == 12 && il[0].opcode == OpCodes.Ldarg_1 &&
                (il[1].opcode == OpCodes.Brtrue_S || il[1].opcode == OpCodes.Brtrue) &&
                il[1].operand is Label && il[5].labels.Contains((Label)il[1].operand) &&
                il[2].opcode == OpCodes.Ldstr && il[3].opcode == OpCodes.Newobj &&
                Equals(il[3].operand, typeof(ArgumentNullException).GetConstructor(new[] { typeof(string) })) &&
                il[4].opcode == OpCodes.Throw)
                il.RemoveRange(0, 5);
            OpCode[] seq = { OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Ldarg_2, OpCodes.Ldstr,
                OpCodes.Ldarg_3, OpCodes.Call, OpCodes.Ret };
            if (wrapper.IsStatic || wrapper.ReturnType != target.ReturnType ||
                !wrapper.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[]{typeof(string), typeof(string), typeof(ShaderMacro[])}) ||
                !il.Select(x => x.opcode).SequenceEqual(seq) || !Equals(il[3].operand, "vs_5_0") || !Equals(il[5].operand, target))
                throw new NotSupportedException("vertex forwarding contract");
        }

        static IEnumerable<CodeInstruction> PrismIL(IEnumerable<CodeInstruction> input, MethodBase original)
        {
            var il = input.ToList();
            var read = typeof(StreamReader).GetMethod("ReadToEnd", Type.EmptyTypes);
            Predicate<CodeInstruction> rootRead = x => x.opcode == OpCodes.Callvirt && x.operand is MethodInfo && ((MethodInfo)x.operand).GetBaseDefinition() == read.GetBaseDefinition();
            var i = il.FindIndex(rootRead);
            if (i < 0 || il.FindLastIndex(rootRead) != i)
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
                if (!Path.IsPathRooted(id) || Path.GetFileName(id) != "vs.hlsl" || Path.GetFileName(Path.GetDirectoryName(id)) != "Pipeline" || !string.Equals(Path.GetFullPath(Path.Combine(gameRoot, "Geometry", "VertexTemplateBase.hlsli")), v.Path, PathComparison))
                    return src;
                var mats = defs.Where(m => m.Name != null && m.Name.StartsWith("MATERIAL_", StringComparison.Ordinal)).ToArray();
                if (mats.Length != 1 || defs.Any(m => m.Name == null || m.Name.StartsWith("TECHNIQUE_", StringComparison.Ordinal)) || defs.Count(m => m.Name == "RENDERING_PASS" && m.Definition == "0") != 1 || defs.Count(m => m.Name == "RENDERING_PASS") != 1 || defs.Count(m => m.Name == "USE_VOXEL_DATA") != 1)
                    return src;
                int j = Array.FindIndex(MaterialNames, n => mats[0].Name == "MATERIAL_" + n.ToUpperInvariant());
                if (j < 0 || !Desktop(v))
                    return src;
                const string vsLf = "5012e8da01c7c0b1dfeb08fc744c6a0e607f5164c5d1721b744d22a3737f1492", vsCrlf = "55ba76e6293977eadddcb5eab662b4b796deacaee91cf6373d2bd52cda285745";
                if (!Reviewed(Contract.Hash(Encoding.UTF8.GetBytes(src)), vsLf, vsCrlf) || !Reviewed(Contract.Hash(File.ReadAllBytes(id)), vsLf, vsCrlf))
                    return src;
                string helper = Path.Combine(Path.GetDirectoryName(id), "material_defines.hlsli");
                if (!Reviewed(Contract.Hash(File.ReadAllBytes(helper)), "789a273deac0789ecf35c3e9e962fb8e5ab466167400ebb7fa0b86558c7a2e65", "0d2f82c272d0e922c0f5c4cfde2ab67babe602067d6a748aef54b7a524a458d3"))
                    return src;
                string mat = MaterialNames[j], dir = "Geometry/Materials/" + mat + "/";
                var data = File.ReadAllBytes(Path.Combine(v.MaterialPaths[j], "Vertex.hlsl"));
                if (Contract.Hash(data) != MaterialHashes[j] || Contract.Hash(v.OriginalBytes) != SourceHash || Contract.Hash(File.ReadAllBytes(v.Path)) != SourceHash)
                    return src;
                string vertex = ShaderText(data).Replace("\"Declarations.hlsli\"", "<" + dir + "Declarations.hlsli>");
                return src.Replace("#include <" + dir + "Vertex.hlsl>", InlineTemplate(vertex, v));
            }
            catch (Exception)
            {
                return src;
            }
        }
    }
}

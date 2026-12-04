using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace DistantTerrainRenderFix
{
    public sealed partial class Plugin
    {
        // LinuxCompat owns Compile, its native include callback, and its cache.
        // Change only the text read by BOTH of its file-based compiler paths.
        static MethodInfo ValidateLinux(MethodInfo compiler, out MethodInfo read)
        {
            var info = Harmony.GetPatchInfo(compiler);
            if (info == null || info.Prefixes.Count != 1 || info.Postfixes.Any() ||
                info.Transpilers.Any() || info.Finalizers.Any() || info.Prefixes[0].owner != "LinuxCompat")
                throw new NotSupportedException("expected exclusive LinuxCompat Compile prefix");
            var prefix = info.Prefixes[0].PatchMethod;
            if (Harmony.GetPatchInfo(prefix)?.Owners.Any() == true || prefix.Name != "Prefix" || prefix.DeclaringType.FullName != "ClientPlugin.Patches.Rendering.ShaderCompilerPatch" ||
                Contract.Fingerprint(prefix, true) != "ca38f179e5445b53775f8cdb972c412b7aa498a01baadbe4c0b7041a7590edcd")
                throw new NotSupportedException("unknown LinuxCompat prefix");
            var type = prefix.Module.Assembly.GetType("ClientPlugin.Compatibility.Rendering.D3DCompilerLinux", true);
            var expected = new Dictionary<string,string> {
                {"Preprocess", "e0b15f04f5c02f032a9651331ea8fbf05cba715209b3670b9578417392b4363c"},
                {"Compile", "255fe90dc4901b3f5acf691fa3d6146d18f6015ad3425e35d26a3772e7a82ff3"},
                {"ReadSource", "ddf9e615fcb89a2e33f77806d3b3a5c564f9c8ff19e952a27c1ea1607906fbf3"}
            };
            read = null;
            foreach (var pair in expected)
            {
                var method = type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic).Single(m =>
                    m.Name == pair.Key && m.GetParameters()[0].ParameterType == typeof(string));
                if (Contract.Fingerprint(method, true) != pair.Value || Harmony.GetPatchInfo(method)?.Owners.Any() == true)
                    throw new NotSupportedException("unknown or occupied LinuxCompat " + pair.Key);
                if (method.Name == "ReadSource") read = method;
            }
            return prefix;
        }

        static IEnumerable<CodeInstruction> LinuxIL(IEnumerable<CodeInstruction> input)
        {
            var il = input.ToList();
            var call = typeof(File).GetMethod("ReadAllText", new[] { typeof(string) });
            int i = il.FindIndex(x => Equals(x.operand, call));
            if (i < 0 || il.Count(x => Equals(x.operand, call)) != 1) throw new NotSupportedException("read anchor");
            il.InsertRange(i + 1, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Plugin), "LinuxSource")) });
            return il;
        }

        static string LinuxSource(string src, string path)
        {
            var v = active;
            if (v == null || path == null || Path.GetFileName(path) != "Vertex.hlsl") return src;
            int i = Array.IndexOf(v.MaterialPaths, Path.GetDirectoryName(path));
            if (i < 0 || !Desktop(v)) return src; // includes override roots, lookalikes and differently cased files
            try
            {
                var data = File.ReadAllBytes(path);
                if (Contract.Hash(data) != MaterialHashes[i] || ShaderText(data) != src || Contract.Hash(File.ReadAllBytes(v.Path)) != SourceHash) return src;
                return InlineTemplate(src, v);
            }
            catch (IOException) { return src; }
            catch (UnauthorizedAccessException) { return src; }
        }
    }
}

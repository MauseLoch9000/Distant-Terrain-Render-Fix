using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Security.Cryptography;
using HarmonyLib;

namespace DistantTerrainRenderFix
{
    internal static class Contract
    {
        internal static string Hash(byte[] bytes)
        {
            using (var h = SHA256.Create())
                return BitConverter.ToString(h.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        static string Member(MemberInfo m)
        {
            return (m.DeclaringType == null ? "" : m.DeclaringType.Assembly.GetName().Name + ":" + m.DeclaringType.FullName + "::") + m;
        }

        internal static string Fingerprint(MethodInfo m, bool portable = false)
        {
            var body = m.GetMethodBody();
            var il = PatchProcessor.GetOriginalInstructions(m);
            var labels = new Dictionary<Label, int>();
            for (int i = 0; i < il.Count; i++)
                foreach (var l in il[i].labels)
                    labels[l] = i;
            var text = new StringBuilder(Member(m) + "|" + m.Attributes + "|" + body.InitLocals);
            foreach (var l in body.LocalVariables)
                text.Append("|L:" + l.LocalType + ":" + l.IsPinned);
            foreach (var eh in body.ExceptionHandlingClauses)
                text.Append("|EH:" + eh.Flags + ":" + eh.TryOffset + ":" + eh.TryLength + ":" + eh.HandlerOffset + ":" + eh.HandlerLength + ":" + (eh.Flags == ExceptionHandlingClauseOptions.Clause ? eh.CatchType.ToString() : ""));
            foreach (var ins in il)
            {
                object o = ins.operand;
                string v = o is MemberInfo ? Member((MemberInfo)o) : o is Label ? labels[(Label)o].ToString() : o is Label[] ? string.Join(",", ((Label[])o).Select(k => labels[k])) : o is LocalBuilder ? ((LocalBuilder)o).LocalIndex.ToString() : Convert.ToString(o, CultureInfo.InvariantCulture);
                text.Append("\n" + ins.opcode.Name + ":" + v);
            }

            var s = text.ToString();
            if (portable)
                s = s.Replace(m.Module.Assembly.GetName().Name + ":Prism.Common.", "$PRISM:Prism.Common.");
            return Hash(Encoding.UTF8.GetBytes(s));
        }

        internal static MethodInfo[] Targets(Assembly r)
        {
            var c = r.GetType("VRageRender.MyShaderCompiler", true);
            var t = c.GetNestedType("MyIncludeProcessor", BindingFlags.NonPublic);
            return new[]
            {
                t.GetMethod("Open"),
                c.GetMethods(BindingFlags.Static | BindingFlags.NonPublic).Single(x => x.Name == "Compile" && x.GetParameters().Length == 11),
                c.GetMethod("PreprocessShader", BindingFlags.Static | BindingFlags.NonPublic),
            };
        }
    }
}

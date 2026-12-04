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
            return FingerprintInstructions(m, portable, PatchProcessor.GetOriginalInstructions(m));
        }

        internal static string PrismFlow(MethodInfo m)
        {
            var il = PatchProcessor.GetOriginalInstructions(m);
            // Exception parameter names affect diagnostics, not the source passed to
            // preprocessing or compilation. Never normalize a shader/cache literal.
            var ctor = typeof(ArgumentNullException).GetConstructor(new[] { typeof(string) });
            for (int i = 0; i + 2 < il.Count; i++)
                if (il[i].opcode == OpCodes.Ldstr && il[i+1].opcode == OpCodes.Newobj &&
                    Equals(il[i+1].operand, ctor) && il[i+2].opcode == OpCodes.Throw)
                    il[i].operand = "shaderSource";
            return FingerprintInstructions(m, true, il);
        }

        static string FingerprintInstructions(MethodInfo m, bool portable, List<CodeInstruction> il)
        {
            var body = m.GetMethodBody();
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
            if (portable && m.DeclaringType.Namespace != null && m.DeclaringType.Namespace.StartsWith("ClientPlugin.", StringComparison.Ordinal))
                s = s.Replace(m.Module.Assembly.GetName().Name + ":ClientPlugin.", "$COMPAT:ClientPlugin.");
            return Hash(Encoding.UTF8.GetBytes(s));
        }

        // Engine contracts deliberately do not share Prism's fingerprint format.
        // These are typed IL graphs: local numbers are alpha-renamed, branch operands
        // are graph edges, and calls/fields bind to complete declaring-type signatures.
        // No runtime/OS selection, metadata tokens, IL offsets or assembly versions.
        static string TypeName(Type t)
        {
            if (t.IsByRef) return TypeName(t.GetElementType()) + "&";
            if (t.IsArray) {
                Require(t == t.GetElementType().MakeArrayType(), "array shape");
                return TypeName(t.GetElementType()) + "[]";
            }
            string scope = t.Assembly == typeof(object).Assembly ? "$core" : t.Assembly.GetName().Name;
            if (t.IsGenericType)
                return scope + ":" + t.GetGenericTypeDefinition().FullName + "<" + string.Join(",", t.GetGenericArguments().Select(TypeName)) + ">";
            return scope + ":" + t.FullName;
        }

        static string Binding(MemberInfo m)
        {
            if (m is Type) return TypeName((Type)m);
            var method = m as MethodBase;
            var field = m as FieldInfo;
            return TypeName(m.DeclaringType) + "::" + m.Name + (method != null
                ? "(" + string.Join(",", method.GetParameters().Select(p => TypeName(p.ParameterType))) + ")" +
                    (method is MethodInfo ? ":" + TypeName(((MethodInfo)method).ReturnType) : "")
                : field != null ? ":" + TypeName(field.FieldType) : "");
        }

        static void Require(bool condition, string detail)
        {
            if (!condition) throw new NotSupportedException("renderer contract: " + detail);
        }

        // Exposed internally for mutation controls; production always reads original IL
        // after checking Harmony ownership, never a transpiler-supplied baseline.
        // Elide only single-entry console blocks dominated by the reviewed
        // Target==PS4 || Target==PS5 dispatch. Open also checks the actual target
        // before substitution. A side entry, switch or internal EH boundary refuses.
        static IList<CodeInstruction> DesktopSlice(MethodBase method, IList<CodeInstruction> input)
        {
            if (method.Name != "Compile" && method.Name != "PreprocessShader") return input;
            var il = input.Select(x => new CodeInstruction(x)).ToList();
            // Build the proof on non-NOP instructions, preserving EH and branch labels.
            var live = Enumerable.Range(0, il.Count).Where(i => il[i].opcode != OpCodes.Nop).ToArray();
            var labels = new Dictionary<Label, int>();
            for (int i = 0; i < il.Count; i++) foreach (var l in il[i].labels) labels.Add(l,i);
            const string getter = "VRage.Render11:VRageRender.MyShaderCompiler::get_Target():VRage.Render:VRage.Render.TargetPlatform";
            Func<int,bool> target = i => il[i].opcode == OpCodes.Call && il[i].operand is MethodInfo && Binding((MethodInfo)il[i].operand) == getter;
            for (int k = 0; k + 6 < live.Length; k++)
            {
                int first=live[k], a=live[k+2], b=live[k+5], begin=live[k+6];
                if (!target(first) || !target(live[k+3]) || il[live[k+1]].opcode != OpCodes.Ldc_I4_3 || il[live[k+4]].opcode != OpCodes.Ldc_I4_4 ||
                    (il[a].opcode != OpCodes.Beq && il[a].opcode != OpCodes.Beq_S) || (il[b].opcode != OpCodes.Bne_Un && il[b].opcode != OpCodes.Bne_Un_S)) continue;
                int entry=labels[(Label)il[a].operand], end=labels[(Label)il[b].operand];
                if (entry <= b || entry > begin || end <= begin) continue;
                for (int i=0; i<il.Count; i++)
                {
                    if (i > first && i < end) Require(il[i].blocks.Count == 0,"console exception boundary");
                    if (i >= entry && i < end || i == a || i == b) continue;
                    Require(!(il[i].operand is Label[]),"switch in compiler");
                    if (il[i].operand is Label) { int dest=labels[(Label)il[i].operand]; Require(dest <= first || dest >= end,"console side entry"); }
                }
                for (int i=entry;i<end;i++) { il[i].opcode=OpCodes.Nop; il[i].operand=null; }
            }
            return il;
        }

        internal static string EngineGraph(MethodBase method, IList<CodeInstruction> il)
        {
            var body = method.GetMethodBody();
            Require(body != null && !method.ContainsGenericParameters, "managed body");
            il = DesktopSlice(method, il);
            var live = il.Where(x => x.opcode != OpCodes.Nop).ToList();
            var locals = new Dictionary<int, int>();
            Func<int, int> position = index =>
            {
                while (index < il.Count && il[index].opcode == OpCodes.Nop) index++;
                return index == il.Count ? live.Count : live.IndexOf(il[index]);
            };
            Func<Label, int> target = label =>
            {
                var matches = Enumerable.Range(0, il.Count).Where(n => il[n].labels.Contains(label)).ToArray();
                Require(matches.Length == 1, "branch binding");
                return position(matches[0]);
            };
            var text = new StringBuilder();
            foreach (var instruction in live)
            {
                string op = instruction.opcode.Name, value = "";
                object operand = instruction.operand;
                if (op.StartsWith("ldloc", StringComparison.Ordinal) || op.StartsWith("stloc", StringComparison.Ordinal))
                {
                    int n = operand is LocalBuilder ? ((LocalBuilder)operand).LocalIndex : operand != null ? Convert.ToInt32(operand, CultureInfo.InvariantCulture) : int.Parse(op.Substring(op.Length - 1), CultureInfo.InvariantCulture);
                    Require(n >= 0 && n < body.LocalVariables.Count && !body.LocalVariables[n].IsPinned, "local binding");
                    if (!locals.ContainsKey(n)) locals[n] = locals.Count;
                    value = "v" + locals[n] + ":" + TypeName(body.LocalVariables[n].LocalType);
                    op = op.StartsWith("ldloca", StringComparison.Ordinal) ? "ldloca" : op.StartsWith("ldloc", StringComparison.Ordinal) ? "ldloc" : "stloc";
                }
                else if (op.StartsWith("ldarg", StringComparison.Ordinal) || op.StartsWith("starg", StringComparison.Ordinal))
                {
                    value = operand == null ? op.Substring(op.Length - 1) : Convert.ToString(operand, CultureInfo.InvariantCulture);
                    op = op.StartsWith("ldarga", StringComparison.Ordinal) ? "ldarga" : op.StartsWith("ldarg", StringComparison.Ordinal) ? "ldarg" : "starg";
                }
                else if (op.StartsWith("ldc.i4", StringComparison.Ordinal))
                {
                    value = operand != null ? Convert.ToString(operand, CultureInfo.InvariantCulture) : op == "ldc.i4.m1" ? "-1" : op.Substring(op.Length - 1);
                    op = "ldc.i4";
                }
                else if (operand is Label)
                {
                    value = "@" + target((Label)operand);
                    if (op.EndsWith(".s", StringComparison.Ordinal)) op = op.Substring(0, op.Length - 2);
                }
                else if (operand is MemberInfo) value = Binding((MemberInfo)operand);
                else if (operand is string)
                {
                    // Only nonempty diagnostics occur in these four reviewed bodies.
                    // Empty strings (failure hash) retain their actual value.
                    value = ((string)operand).Length == 0 ? "" : "$diagnostic";
                }
                else if (operand != null) value = Convert.ToString(operand, CultureInfo.InvariantCulture);
                text.Append(op).Append(value == "" ? "" : " " + value).Append('\n');
            }
            // Harmony attaches EH boundaries to instructions. Include boundaries on
            // NOPs as well; dropping them would silently accept changed catch/finally.
            for (int i = 0; i < il.Count; i++)
                foreach (var block in il[i].blocks)
                    text.Append("EH ").Append(position(i)).Append(' ').Append(block.blockType).Append(' ')
                        .Append(block.catchType == null ? "" : TypeName(block.catchType)).Append('\n');
            return text.ToString().TrimEnd('\n');
        }

        internal static MethodInfo[] Targets(Assembly renderer)
        {
            var compiler = renderer.GetType("VRageRender.MyShaderCompiler", true);
            var include = compiler.GetNestedType("MyIncludeProcessor", BindingFlags.NonPublic);
            Require(include != null, "include type");
            var result = new[]
            {
                include.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Single(m => Binding(m) == OpenBinding),
                compiler.GetMethods(BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly).Single(m => Binding(m) == CompileBinding),
                compiler.GetMethods(BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly).Single(m => Binding(m) == PreprocessBinding)
            };
            return result;
        }

        internal static void Renderer(Assembly renderer, MethodInfo[] methods)
        {
            CheckRenderer(renderer, methods, null);
        }

        // The only alternate is a fully validated LinuxCompat Compile prefix.
        internal static void CheckRenderer(Assembly renderer, MethodInfo[] methods, MethodInfo validatedPrefix)
        {
            Require(renderer.GetName().Name == "VRage.Render11" && methods.SequenceEqual(Targets(renderer)), "target bindings");
            var constructor = methods[0].DeclaringType.GetConstructors(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                .Single(c => Binding(c) == ConstructorBinding);
            var roots = new MethodBase[] { methods[0], constructor, methods[1], methods[2] };
            // Own only Open. Refuse existing hooks on the checked chain and its
            // cache/include/target operations, not arbitrary transitive diagnostics.
            var essential = new HashSet<MethodBase>(roots);
            essential.Add(methods[0].DeclaringType.GetMethod("Close", new[] { typeof(System.IO.Stream) }));
            foreach (var root in roots)
                foreach (var op in DesktopSlice(root, PatchProcessor.GetOriginalInstructions(root)))
                {
                    var dependency = op.operand as MethodBase;
                    if (dependency == null) continue;
                    var owner = dependency.DeclaringType;
                    if (dependency.Module.Assembly == renderer || owner == typeof(System.IO.FileStream) || owner == typeof(System.IO.Path) ||
                        (owner == typeof(System.IO.File) && dependency.Name == "ReadAllText") ||
                        (owner.FullName == "SharpDX.D3DCompiler.ShaderBytecode" && (dependency.Name == "Compile" || dependency.Name == "PreprocessFromFile")))
                        essential.Add(dependency);
                }
            // Cache overloads can forward to a different cache lookup. A patch there
            // is just as material as a patch on the immediate callsite.
            var cache = renderer.GetType("VRage.Render11.Shader.MyShaderCache", true);
            foreach (var m in cache.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                if (m.Name == "TryFetch" || m.Name == "GetShaderHash" || m.Name == "Store") essential.Add(m);
            foreach (var m in essential)
            {
                if (validatedPrefix != null && Equals(m, methods[1]))
                {
                    var info = Harmony.GetPatchInfo(m);
                    Require(info != null && info.Prefixes.Count == 1 && info.Prefixes[0].owner == "LinuxCompat" &&
                        Equals(info.Prefixes[0].PatchMethod, validatedPrefix) && !info.Postfixes.Any() &&
                        !info.Transpilers.Any() && !info.Finalizers.Any(), "alternate compiler conflict");
                    continue;
                }
                Require(Harmony.GetPatchInfo(m)?.Owners.Any() != true, "essential patch conflict: " + m.DeclaringType.FullName + "." + m.Name);
            }
            for (int i = 0; i < roots.Length; i++)
            {
                Require(!roots[i].IsAbstract && roots[i].GetMethodBody().InitLocals, "body flags");
                Require(Hash(Encoding.UTF8.GetBytes(EngineGraph(roots[i], PatchProcessor.GetOriginalInstructions(roots[i])))) == EngineGraphs[i], roots[i].Name + " dataflow/control flow");
            }
        }

        const string OpenBinding = "VRage.Render11:VRageRender.MyShaderCompiler+MyIncludeProcessor::Open(SharpDX.D3DCompiler:SharpDX.D3DCompiler.IncludeType,$core:System.String,$core:System.IO.Stream):$core:System.IO.Stream";
        const string ConstructorBinding = "VRage.Render11:VRageRender.MyShaderCompiler+MyIncludeProcessor::.ctor($core:System.String)";
        const string CompileBinding = "VRage.Render11:VRageRender.MyShaderCompiler::Compile($core:System.String,SharpDX:SharpDX.Direct3D.ShaderMacro[],VRage.Render11:VRageRender.MyShaderProfile,$core:System.String,$core:System.Boolean,$core:System.Boolean,$core:System.Boolean&,$core:System.String&,$core:System.String&,$core:System.Boolean,$core:System.Boolean):$core:System.Byte[]";
        const string PreprocessBinding = "VRage.Render11:VRageRender.MyShaderCompiler::PreprocessShader($core:System.String,SharpDX:SharpDX.Direct3D.ShaderMacro[],$core:System.String&):$core:System.String";

        // Reviewed from the shipped renderer IL (not the decompiler's shortened
        // overloads). Explicit graph edges preserve cache-hit/miss, failure returns,
        // invalidateCache, optimize flags and catch/finally behavior. In particular
        // the same source/profile/hash flow to hash/fetch/store, while the cold
        // compiler receives ReadAllText(filepath), merged macros and Include(filepath).
        static readonly string[] EngineGraphs = { "24fbb9192e5d2c58bf66d36c19ec33a4781202e262bb7e8350a5f139c35dd00b", "dc00916eedc2f94545f0f28a4658775709d1575c604711c5dec8227ca8897556", "b34188c919a25574482a4392c6dc617b629bd9501096977436ce24700c9c4f3d", "46e4535c2dfd9758b3bbdb86f6a9e9c0b74252bed7c8de1f3b56dfb05ede3dd0" };
    }
}

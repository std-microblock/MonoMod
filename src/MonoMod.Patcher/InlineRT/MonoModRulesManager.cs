using Mono.Cecil;
using MonoMod.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace MonoMod.InlineRT
{
    public static class MonoModRulesManager
    {

        private static readonly Assembly MonoModAsm = typeof(MonoModRulesManager).Assembly;

        private static long PrevID;
        private static readonly object ModderMapLock = new object();
        private static readonly Dictionary<long, WeakReference> ModderMap = new Dictionary<long, WeakReference>();
        private static readonly Dictionary<WeakReference, long> IDMap = new Dictionary<WeakReference, long>(new WeakReferenceComparer());
        private static readonly ConditionalWeakTable<Assembly, WeakReference> RulesAssemblyModderMap = new ConditionalWeakTable<Assembly, WeakReference>();
        private static readonly ConcurrentDictionary<string, Lazy<byte[]>> RulesAssemblyCache = new ConcurrentDictionary<string, Lazy<byte[]>>();

        public static MonoModder Modder
        {
            get
            {
                var st = new StackTrace();
                for (var i = 1; i < st.FrameCount; i++)
                {
                    StackFrame frame = st.GetFrame(i);
                    MethodBase method = frame.GetMethod();
                    Assembly asm = method.DeclaringType.Assembly;
                    if (asm == MonoModAsm)
                        continue;
                    if (RulesAssemblyModderMap.TryGetValue(asm, out WeakReference mappedModder)
                        && mappedModder.Target is MonoModder mapped)
                        return mapped;
                    MonoModder modder = GetModder(method.DeclaringType.Assembly.GetName().Name);
                    if (modder != null)
                        return modder;
                }
                return null;
            }
        }

        public static Type RuleType
        {
            get
            {
                var st = new StackTrace();
                for (var i = 1; i < st.FrameCount; i++)
                {
                    StackFrame frame = st.GetFrame(i);
                    MethodBase method = frame.GetMethod();
                    Assembly asm = method.DeclaringType.Assembly;
                    if (asm != MonoModAsm)
                        return method.DeclaringType;
                }
                return null;
            }
        }

        public static void Register(MonoModder self)
        {
            var weak = new WeakReference(self);
            lock (ModderMapLock)
            {
                if (IDMap.ContainsKey(weak))
                    throw new InvalidOperationException("MonoModder instance already registered in MMILProxyManager");
                var id = IDMap[weak] = PrevID++;
                ModderMap[id] = weak;
            }
        }

        public static long GetId(MonoModder self)
        {
            var weak = new WeakReference(self);
            lock (ModderMapLock)
            {
                if (!IDMap.TryGetValue(weak, out var id))
                    throw new InvalidOperationException("MonoModder instance wasn't registered in MMILProxyManager");
                return id;
            }
        }

        public static MonoModder GetModder(string asmName)
        {
            var idString = asmName;
            var idIndex = idString.IndexOf("[MMILRT, ID:", StringComparison.Ordinal);
            if (idIndex == -1)
                return null;
            idString = idString.Substring(idIndex + 12);
            idString = idString.Substring(0, idString.IndexOf(']', StringComparison.Ordinal));
            if (!long.TryParse(idString, out var id))
                throw new InvalidOperationException($"Cannot get MonoModder ID from assembly name {asmName}");
            lock (ModderMapLock)
            {
                if (!ModderMap.TryGetValue(id, out WeakReference modder) || !modder.IsAlive)
                    return null;
                return (MonoModder)modder.Target;
            }
        }

        public static Type ExecuteRules(this MonoModder self, TypeDefinition orig)
        {
            var scope = (ModuleDefinition)orig.Scope;
            if (!self.DependencyMap.ContainsKey(scope))
            {
                // Runtime relinkers can parse rules by passing the "rule module" directly.
                // Unfortunately, it bypasses the "MonoMod split upgrade hack."
                // This hack fixes that hack.
                self.MapDependencies(scope);
                // Don't add scope to Mods, as that'd affect any further patching passes.
            }

            var cacheKey = $"{scope.Mvid:N}|{orig.FullName}|{scope.Architecture}|{scope.Runtime}|{string.Join(";", scope.AssemblyReferences.Select(reference => reference.FullName).OrderBy(name => name, StringComparer.Ordinal))}";
            var cached = RulesAssemblyCache.GetOrAdd(cacheKey, _ => new Lazy<byte[]>(
                () => BuildRulesAssembly(self, orig),
                LazyThreadSafetyMode.ExecutionAndPublication));

            Assembly asm = Assembly.Load(cached.Value);
            RulesAssemblyModderMap.Add(asm, new WeakReference(self));

            Type rules = asm.GetType(orig.FullName);
            RuntimeHelpers.RunClassConstructor(rules.TypeHandle);

            return rules;
        }

        private static byte[] BuildRulesAssembly(MonoModder self, TypeDefinition orig)
        {
            var scope = (ModuleDefinition)orig.Scope;
            var wrapper = ModuleDefinition.CreateModule(
                $"{orig.Module.Name.Substring(0, orig.Module.Name.Length - 4)}.MonoModRules [MMILRT]",
                new ModuleParameters()
                {
                    Architecture = orig.Module.Architecture,
                    AssemblyResolver = self.AssemblyResolver,
                    Kind = ModuleKind.Dll,
                    MetadataResolver = orig.Module.MetadataResolver,
                    Runtime = TargetRuntime.Net_2_0
                }
            );
            MonoModder wrapperMod = new MonoModRulesModder()
            {
                Module = wrapper,
                Orig = orig,

                CleanupEnabled = false,

                DependencyDirs = self.DependencyDirs,
                MissingDependencyResolver = self.MissingDependencyResolver
            };
            wrapperMod.WriterParameters.WriteSymbols = false;
            wrapperMod.WriterParameters.SymbolWriterProvider = null;

            var missingDependencyThrow = self.MissingDependencyThrow;
            self.MissingDependencyThrow = false;

            try
            {
                // Copy all dependencies.
                wrapper.AssemblyReferences.AddRange(scope.AssemblyReferences);
                wrapperMod.DependencyMap[wrapper] = new List<ModuleDefinition>(self.DependencyMap[scope]);

                // Only add a copy of the map - adding the MMILRT asm itself to the map only causes issues.
                wrapperMod.DependencyCache.AddRange(self.DependencyCache);
                foreach (KeyValuePair<ModuleDefinition, List<ModuleDefinition>> mapping in self.DependencyMap)
                    wrapperMod.DependencyMap[mapping.Key] = new List<ModuleDefinition>(mapping.Value);

                wrapperMod.Mods.AddRange(self.Mods);
                // Required as the relinker only deep-relinks if the method the type comes from is a mod.
                // Fixes nasty reference import sharing issues.
                wrapperMod.Mods.Add(self.Module);

                wrapperMod.PrePatchType(orig, forceAdd: true);
                wrapperMod.PatchType(orig);
                // wrapperMod.PatchRefsInType(wrapper.GetType(orig.FullName));
                wrapperMod.PatchRefs(); // Runs any special passes in-between, f.e. upgrading from pre-split to post-split.

                using (var asmStream = new MemoryStream())
                {
                    wrapperMod.Write(asmStream);
                    return asmStream.ToArray();
                }
            }
            finally
            {
                self.MissingDependencyThrow = missingDependencyThrow;
            }
        }

    }
}

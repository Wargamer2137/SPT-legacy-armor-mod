using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace LegacyArmor.Client
{
    [BepInPlugin(Guid, "Legacy Armor", "1.4.0")]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.dezek.legacyarmor.server";
        private Harmony harmony;
        internal static ManualLogSource Log;
        internal static ConfigEntry<bool> Enabled, Trace, HeavyArmParity;
        private void Awake()
        {
            Log = Logger;
            Enabled = Config.Bind("General", "HighestClassOnly", true, "Select only one functional armor piece for each matching hit.");
            HeavyArmParity = Config.Bind("General", "HeavyArmsUseChestArmor", true, "For carriers with shoulder slots, use torso armor for arm impacts. Keep enabled with server fullHeavyArmCoverage.");
            Trace = Config.Bind("Debug", "LogSelections", false, "Log selected armor and suppressed layers to BepInEx/LogOutput.log.");
            harmony = new Harmony(Guid);
            try { Hooks.Install(harmony); }
            catch (Exception ex)
            {
                harmony.UnpatchSelf();
                Logger.LogError("Highest-class patch NOT active; previous server coverage may still apply. " + ex);
            }
        }
        private void OnDestroy() { harmony?.UnpatchSelf(); }
    }

    internal static class Hooks
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        private static Type armorType, playerType, bodyType, plateType;
        private static MethodInfo match;
        private static Type listType;
        private static object thoraxBody, noPlate;
        private static readonly HashSet<string> ArmNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "LeftUpperArm", "LeftForearm", "RightUpperArm", "RightForearm" };
        private static readonly Dictionary<ushort, OpCode> Ops = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null))
            .GroupBy(o => unchecked((ushort)o.Value)).ToDictionary(g => g.Key, g => g.First());
        [ThreadStatic] private static Scope current;
        [ThreadStatic] private static bool nativeMatch;
        private static bool warned;
        private sealed class Scope
        {
            public IList Armors;
            public object Player;
            public readonly Dictionary<string, object> Winners = new Dictionary<string, object>();
        }
        private static IEnumerable<Type> Types(Assembly a)
        {
            try { return a.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); }
        }
        private static Type FindType(IEnumerable<Type> types, string name, string fullName = null) =>
            types.FirstOrDefault(t => t.FullName == fullName) ?? types.FirstOrDefault(t => t.Name == name);
        private static HarmonyMethod HM(string name) => new HarmonyMethod(typeof(Hooks).GetMethod(name, Any));
        private static bool ArmorList(Type t) => t != null && typeof(IList).IsAssignableFrom(t) && t.IsGenericType && t.GetGenericArguments().Length == 1 && t.GetGenericArguments()[0] == armorType;
        private static bool Same(MethodBase a, MethodBase b) => a != null && b != null && a.Module == b.Module && a.MetadataToken == b.MetadataToken;
        private static bool ArmorMethod(MethodBase m) => m.DeclaringType == armorType && (m.Name == "ApplyDamage" || m.Name == "SetPenetrationStatus" || m.Name.IndexOf("Ricochet", StringComparison.OrdinalIgnoreCase) >= 0 || m.Name.IndexOf("Deflect", StringComparison.OrdinalIgnoreCase) >= 0);
        private static bool Collector(MethodBase m) => m.Name == "GetPutOnArmorsNonAlloc" && m.GetParameters().Any(p => ArmorList(p.ParameterType));
        private static bool HitFamily(Type t)
        {
            for (; t != null; t = t.DeclaringType)
                if (playerType.IsAssignableFrom(t) || t.Name.IndexOf("Bullet", StringComparison.OrdinalIgnoreCase) >= 0 || t.Name.IndexOf("BodyPartCollider", StringComparison.OrdinalIgnoreCase) >= 0 || t.Name.IndexOf("ArmorPlateCollider", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
        private static IEnumerable<MethodBase> Calls(MethodInfo m)
        {
            byte[] il;
            try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { il = null; }
            if (il == null) yield break;
            for (int i = 0; i < il.Length;)
            {
                ushort code = il[i++];
                if (code == 0xfe) { if (i >= il.Length) yield break; code = (ushort)(0xfe00 | il[i++]); }
                if (!Ops.TryGetValue(code, out var op)) yield break;
                int size;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: size = 0; break;
                    case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar: size = 1; break;
                    case OperandType.InlineVar: size = 2; break;
                    case OperandType.InlineI8: case OperandType.InlineR: size = 8; break;
                    case OperandType.InlineSwitch:
                        if (i + 4 > il.Length) yield break;
                        int n = BitConverter.ToInt32(il, i); if (n < 0 || n > (il.Length-i-4)/4) yield break; size = 4 + 4*n; break;
                    default: size = 4; break;
                }
                if (i + size > il.Length) yield break;
                if (op.OperandType == OperandType.InlineMethod)
                {
                    MethodBase target = null;
                    try { target = m.Module.ResolveMethod(BitConverter.ToInt32(il, i), m.DeclaringType?.GetGenericArguments(), m.GetGenericArguments()); } catch { }
                    if (target != null) yield return target;
                }
                i += size;
            }
        }
        internal static void Install(Harmony h)
        {
            var game = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Assembly-CSharp") ?? throw new Exception("Assembly-CSharp not loaded");
            var types = Types(game).ToList();
            // Some EFT component definitions are split into ItemComponent.Types.
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name == "ItemComponent.Types")) types.AddRange(Types(a));
            armorType = FindType(types, "ArmorComponent", "EFT.InventoryLogic.ArmorComponent") ?? throw new Exception("ArmorComponent missing");
            playerType = FindType(types, "Player", "EFT.Player") ?? throw new Exception("Player missing");
            match = armorType.GetMethods(Any).SingleOrDefault(m => m.Name == "ShotMatches" && m.ReturnType == typeof(bool) && m.GetParameters().Length == 2 && m.GetParameters().All(p => p.ParameterType.IsEnum)) ?? throw new Exception("Expected ShotMatches signature missing");
            bodyType = match.GetParameters()[0].ParameterType;
            plateType = match.GetParameters()[1].ParameterType;
            listType = typeof(List<>).MakeGenericType(armorType);
            thoraxBody = Enum.Parse(bodyType, "RibcageUp", true);
            noPlate = Enum.ToObject(plateType, 0);
            var damage = armorType.GetMethods(Any).SingleOrDefault(m => m.Name == "ApplyDamage" && m.ReturnType == typeof(float) && m.GetParameters().Any(p => p.ParameterType == bodyType) && m.GetParameters().Any(p => p.ParameterType == plateType) && m.GetParameters().Any(p => ArmorList(p.ParameterType))) ?? throw new Exception("Expected ApplyDamage signature missing");
            var scopes = new HashSet<MethodInfo>(); var collectors = new HashSet<MethodBase>(); int matches = 0;
            foreach (var t in types.Where(t => !t.ContainsGenericParameters && HitFamily(t)))
            {
                foreach (var m in t.GetMethods(Any | BindingFlags.DeclaredOnly).Where(m => !m.IsAbstract && !m.ContainsGenericParameters))
                {
                    var calls = Calls(m).ToArray();
                    bool doesMatch = calls.Any(c => Same(c, match));
                    bool doesDamage = calls.Any(ArmorMethod);
                    var gets = calls.Where(Collector).ToArray();
                    if (doesMatch) matches++;
                    foreach (var c in gets) collectors.Add(c);
                    if (doesMatch || doesDamage || (gets.Length > 0 && (m.GetParameters().Any(p => p.ParameterType == bodyType || p.ParameterType == plateType || p.ParameterType.Name.IndexOf("Bullet", StringComparison.OrdinalIgnoreCase) >= 0 || p.ParameterType.Name.IndexOf("DamageInfo", StringComparison.OrdinalIgnoreCase) >= 0) || m.Name.IndexOf("Shot", StringComparison.OrdinalIgnoreCase) >= 0 || m.Name.IndexOf("Damage", StringComparison.OrdinalIgnoreCase) >= 0)))
                    { scopes.Add(m); foreach (var c in gets) collectors.Add(c); }
                }
            }
            // Fail explicitly rather than claiming the entire hit pipeline was hooked.
            if (matches == 0 || collectors.Count == 0) throw new Exception($"Expected hit callers or armor collectors not found: matches={matches}, collectors={collectors.Count}");
            foreach (var m in scopes)
            {
                h.Patch(m, prefix: HM(m.IsStatic ? nameof(EnterStatic) : nameof(EnterInstance)), finalizer: HM(nameof(Exit)));
                if (Plugin.Trace.Value) Plugin.Log.LogInfo("Hit scope: " + m.DeclaringType.FullName + "." + m.Name);
            }
            foreach (var m in collectors) h.Patch(m, postfix: HM(nameof(Capture)));
            h.Patch(match, postfix: HM(nameof(MatchPostfix)));
            h.Patch(damage, prefix: HM(nameof(DamagePrefix)));
            var pen = armorType.GetMethods(Any).SingleOrDefault(m => m.Name == "SetPenetrationStatus" && m.ReturnType == typeof(void) && m.GetParameters().Length == 1);
            if (pen != null) h.Patch(pen, prefix: HM(nameof(PenetrationPrefix)));
            else Plugin.Log.LogWarning("Direct penetration hook not found; relying on ShotMatches filtering.");
            Plugin.Log.LogInfo($"Highest-class hooks installed: {scopes.Count} hit scopes, {matches} ShotMatches callers, {collectors.Count} collectors. Verify in raid.");
        }
        private static IList FindList(object[] args) => args?.OfType<IList>().FirstOrDefault(x => ArmorList(x.GetType()));
        private static void EnterStatic(object[] __args, out bool __state) => Enter(null, __args, out __state);
        private static void EnterInstance(object __instance, object[] __args, out bool __state) => Enter(__instance, __args, out __state);
        private static void Enter(object instance, object[] args, out bool owner)
        {
            owner = false;
            if (!Plugin.Enabled.Value) return;
            if (current == null) { current = new Scope(); owner = true; }
            if (current.Player == null && instance != null && playerType.IsInstanceOfType(instance)) current.Player = instance;
            var list = FindList(args);
            if (list != null && list.Count > 0 && current.Armors == null) current.Armors = list;
        }
        private static Exception Exit(Exception __exception, bool __state)
        { if (__state) current = null; return __exception; }
        private static void Capture(object[] __args)
        {
            if (current == null) return;
            var list = FindList(__args);
            if (list != null) { if (!ReferenceEquals(current.Armors, list)) current.Winners.Clear(); current.Armors = list; }
        }
        private static object Read(object obj, string member)
        {
            if (obj == null) return null;
            var t = obj.GetType();
            var p = AccessTools.Property(t, member);
            if (p != null) return p.GetValue(obj, null);
            return AccessTools.Field(t, member)?.GetValue(obj);
        }
        private static double Number(object x) => x == null ? 0 : Convert.ToDouble(x);
        private static string Id(object armor) => Convert.ToString(Read(Read(armor, "Item"), "Id")) ?? "";
        private static bool Matches(object armor, object body, object plate)
        {
            bool before = nativeMatch; nativeMatch = true;
            try { return (bool)match.Invoke(armor, new[] { body, plate }); }
            finally { nativeMatch = before; }
        }
        // EFT armor components belong to an item. Installed armor uses CurrentAddress.Slot.
        // Consult the *actual* slot / carrier, not the shared plate template.
        private static bool ShoulderSlot(object slot) => new[] { "Name", "ID", "Id", "SlotName" }
            .Any(member => IsShoulder(Convert.ToString(Read(slot, member)) ?? ""));
        private static bool IsShoulder(string name) => string.Equals(name, "Shoulder_l", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "Shoulder_r", StringComparison.OrdinalIgnoreCase);
        private static bool HasShoulders(object carrier)
        {
            if (carrier == null) return false;
            var slots = Read(carrier, "Slots") ?? Read(carrier, "AllSlots") ?? Read(Read(carrier, "Template"), "Slots");
            if (slots is IDictionary dict) slots = dict.Values;
            if (!(slots is IEnumerable seq) || slots is string) return false;
            foreach (var s in seq)
                if (ShoulderSlot(s)) return true;
            return false;
        }
        private static bool SlotHasExpandedCoverage(object slot)
        {
            if (slot == null) return false;
            var zones = Read(slot, "ArmorColliders") ?? Read(Read(slot, "Template"), "ArmorColliders");
            if (!(zones is IEnumerable seq) || zones is string) return false;
            bool arm = false, torso = false;
            foreach (var z in seq)
            {
                var name = Convert.ToString(z) ?? "";
                arm |= ArmNames.Contains(name);
                torso |= string.Equals(name, "RibcageUp", StringComparison.OrdinalIgnoreCase);
            }
            return arm && torso;
        }
        private static bool IsHeavyTorso(object armor)
        {
            if (!Plugin.HeavyArmParity.Value) return false;
            // Native thorax coverage is required; shoulder-only inserts do not enter the chest pool.
            if (!Matches(armor, thoraxBody, noPlate)) return false;
            var item = Read(armor, "Item");
            var address = Read(item, "CurrentAddress") ?? Read(item, "Parent");
            var slot = Read(address, "Slot") ?? Read(address, "Container");
            if (ShoulderSlot(slot)) return false;
            if (HasShoulders(item) || SlotHasExpandedCoverage(slot)) return true;
            var container = Read(address, "Container");
            return HasShoulders(Read(slot, "ParentItem")) || HasShoulders(Read(slot, "Parent")) ||
                HasShoulders(Read(container, "ParentItem")) || HasShoulders(Read(container, "Parent")) ||
                HasShoulders(Read(address, "ParentItem")) || HasShoulders(Read(item, "ParentItem"));
        }
        private static bool IsArm(object body) => body != null && ArmNames.Contains(body.ToString());
        private static bool Functional(object armor) => armor != null && armorType.IsInstanceOfType(armor) &&
            Number(Read(armor, "ArmorClass")) > 0 && Number(Read(Read(armor, "Repairable"), "Durability")) > 0;
        private static IList ScopeList()
        {
            if (current == null) return null;
            if (current.Armors != null && current.Armors.Count > 0) return current.Armors;
            return Read(current.Player, "_preAllocatedArmorComponents") as IList;
        }
        private static object Winner(IList list, object body, object plate, object instance)
        {
            if (list == null || list.Count == 0 || body == null || plate == null || !list.Contains(instance)) return null;
            string key = body + "/" + plate;
            if (current != null && current.Winners.TryGetValue(key, out var cached) && list.Contains(cached)) return cached;
            object best = null; double bestClass = -1, bestDura = -1;
            // Prefer a functional heavy carrier's actual torso pool for arm hits. If no
            // functional torso piece is available, retain the native shoulder coverage.
            bool useHeavyTorso = IsArm(body) && Plugin.HeavyArmParity.Value && list.Cast<object>().Any(a => Functional(a) && IsHeavyTorso(a));
            foreach (object a in list)
            {
                if (a == null || !armorType.IsInstanceOfType(a)) continue;
                double cls = Number(Read(a, "ArmorClass"));
                double durability = Number(Read(Read(a, "Repairable"), "Durability"));
                if (cls <= 0 || durability <= 0 || !(useHeavyTorso ? IsHeavyTorso(a) : Matches(a, body, plate))) continue;
                if (best == null || cls > bestClass || (cls == bestClass && (durability > bestDura || (durability == bestDura && string.CompareOrdinal(Id(a), Id(best)) < 0))))
                { best = a; bestClass = cls; bestDura = durability; }
            }
            if (best != null && current != null) current.Winners[key] = best;
            if (best != null && Plugin.Trace.Value) Plugin.Log.LogInfo($"{key}: selected class {bestClass} ({Id(best)}), durability {bestDura}; heavy torso pool={useHeavyTorso}");
            return best;
        }
        private static void Warn(Exception e)
        { if (!warned) { warned = true; Plugin.Log.LogError("Armor selection failed; leaving native behavior: " + e); } }
        private static void MatchPostfix(object __instance, object[] __args, ref bool __result)
        {
            if (nativeMatch || !Plugin.Enabled.Value) return;
            try
            {
                // A chest plate may be a valid arm match even when vanilla returns false.
                // Never modify the incoming physical body hitbox or the plate's global template.
                bool heavyMatch = IsArm(__args[0]) && Functional(__instance) && IsHeavyTorso(__instance);
                if (!__result && !heavyMatch) return;
                if (current == null) { if (heavyMatch) __result = true; return; }
                var best = Winner(ScopeList(), __args[0], __args[1], __instance);
                if (best != null) __result = ReferenceEquals(best, __instance);
                else if (heavyMatch) __result = true;
            }
            catch (Exception e) { Warn(e); }
        }
        private static bool PenetrationPrefix(object __instance, object[] __args)
        {
            if (!Plugin.Enabled.Value || current == null) return true;
            try
            {
                var hit = Read(__args[0], "HittedBallisticCollider");
                var body = Read(hit, "BodyPartColliderType");
                if (body == null || body.GetType() != bodyType) return true;
                var plate = Read(hit, "ArmorPlateColliderType") ?? Enum.ToObject(plateType, 0);
                var best = Winner(ScopeList(), body, plate, __instance);
                return best == null || ReferenceEquals(best, __instance);
            }
            catch (Exception e) { Warn(e); return true; }
        }
        private static bool DamagePrefix(object __instance, object[] __args, ref float __result)
        {
            if (!Plugin.Enabled.Value) return true;
            try
            {
                object body = __args.FirstOrDefault(a => a?.GetType() == bodyType);
                object plate = __args.FirstOrDefault(a => a?.GetType() == plateType);
                var list = FindList(__args);
                // Prefer the per-hit selection even if the native caller has already narrowed its list.
                var full = ScopeList();
                var best = Winner(full != null && full.Contains(__instance) ? full : list, body, plate, __instance);
                if (best == null) return true;
                if (!ReferenceEquals(best, __instance))
                {
                    __result = 0f;
                    if (Plugin.Trace.Value) Plugin.Log.LogInfo("Suppressed armor damage: " + Id(__instance));
                    return false;
                }
                if (list != null && list.Count > 1)
                {
                    // Give native durability code a single-piece list, without mutating its caller's list.
                    var one = (IList)Activator.CreateInstance(listType); one.Add(best);
                    for (int i = 0; i < __args.Length; i++) if (ReferenceEquals(__args[i], list)) __args[i] = one;
                }
            }
            catch (Exception e) { Warn(e); }
            return true;
        }
    }
}

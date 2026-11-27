using System.Text.Json;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Common.Models.Logging;

namespace LegacyArmor;

public sealed record Metadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.dezek.legacyarmor.server";
    public string Name { get; init; } = "Legacy Armor";
    public string Author { get; init; } = "Dezek";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new("1.4.0");
    public SemanticVersioning.Range SptVersion { get; init; } = new("~4.1.6");
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string License { get; init; } = "MIT";
    public bool HasPrepatcher { get; init; } = false;
}

public sealed record Settings
{
    public bool Enabled { get; init; } = true;
    public bool FullThoraxCoverage { get; init; } = true;
    public bool FullHelmetCoverage { get; init; } = true;
    public bool ProtectNeck { get; init; } = true;
    public bool ProtectStomach { get; init; } = true;
    public bool FullHeavyArmCoverage { get; init; } = true;
    public bool FullFaceShieldCoverage { get; init; } = false;
    public bool Verbose { get; init; } = false;
}

internal static class Coverage
{
    internal static readonly string[] Thorax = ["RibcageUp", "SpineTop", "LeftSideChestUp", "RightSideChestUp"];
    internal static readonly string[] LowerSides = ["LeftSideChestDown", "RightSideChestDown"];
    internal static readonly string[] Stomach = ["RibcageLow", "SpineDown", "Pelvis", "PelvisBack"];
    internal static readonly string[] Arms = ["LeftUpperArm", "LeftForearm", "RightUpperArm", "RightForearm"];
    internal static readonly string[] Head = ["HeadCommon", "ParietalHead", "BackHead", "Ears", "Eyes", "Jaw"];
    internal static readonly string[] Neck = ["NeckFront", "NeckBack"];
    internal static readonly string[] TorsoAny = [..Thorax, ..LowerSides, ..Stomach];
    internal static readonly string[] HeadAny = [..Head, ..Neck];
    internal static bool Intersects(IEnumerable<string>? a, IEnumerable<string> b) => a != null && a.Intersect(b, StringComparer.Ordinal).Any();
    internal static string[] Expand(IEnumerable<string>? original, IEnumerable<string> additions) =>
        (original ?? []).Concat(additions).Distinct(StringComparer.Ordinal).ToArray();
}

[Injectable(TypePriority = OnLoadOrder.PostLoad + 100)]
public sealed class LegacyArmorMod(TemplateTable templates, ISptLogger<LegacyArmorMod> logger) : IOnLoad
{
    private const string Headwear = "5a341c4086f77401f2541505";
    private const string Armor = "5448e54d4bdc2dcc718b4568";
    private const string Vest = "5448e5284bdc2dcb718b4567";
    private const string Plate = "644120aa86ffbe10ee032b6f";
    private const string Insert = "65649eb40bf0ed77b8044453";
    private static bool IsArmor(TemplateItemProperties? p) => p?.ArmorClass is > 0 && (p.MaxDurability is > 0 || p.Durability is > 0);

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        Settings cfg;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(typeof(LegacyArmorMod).Assembly.Location)!;
            var path = System.IO.Path.Combine(dir, "config.json");
            cfg = File.Exists(path) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new() : new();
        }
        catch (Exception ex)
        {
            logger.Error($"[Legacy Armor] Invalid config; no changes made: {ex.Message}");
            return Task.CompletedTask;
        }
        if (!cfg.Enabled) return Task.CompletedTask;

        var items = templates.Items.Values.ToDictionary(x => x.Id.ToString(), StringComparer.Ordinal);
        bool IsA(TemplateItem item, string target)
        {
            var parent = item.Parent.ToString();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (seen.Add(parent))
            {
                if (parent == target) return true;
                if (!items.TryGetValue(parent, out var node)) break;
                parent = node.Parent.ToString();
            }
            return false;
        }
        var torso = Coverage.Expand(Coverage.Thorax, Coverage.LowerSides);
        if (cfg.ProtectStomach) torso = Coverage.Expand(torso, Coverage.Stomach);
        var head = cfg.ProtectNeck ? Coverage.Expand(Coverage.Head, Coverage.Neck) : Coverage.Head;
        var torsoInserts = new HashSet<string>(StringComparer.Ordinal);
        var headInserts = new HashSet<string>(StringComparer.Ordinal);
        var shoulderCarriers = new HashSet<string>(StringComparer.Ordinal);
        var shoulderInserts = new HashSet<string>(StringComparer.Ordinal);
        var pendingSlots = new List<(SlotFilter filter, string[] zones, bool clearPlate)>();
        int slotsChanged = 0, itemsChanged = 0, armSlots = 0, armTemplates = 0, heavyTorsoSlots = 0;

        string[] ArmorCandidates(SlotFilter filter)
        {
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            if (filter.Plate is { } fixedPlate) candidates.Add(fixedPlate.ToString());
            if (filter.Filter != null) foreach (var id in filter.Filter) candidates.Add(id.ToString());
            return candidates.Where(id => items.TryGetValue(id, out var entry) && IsArmor(entry.Properties)).ToArray();
        }
        bool IsBodyCarrier(TemplateItem item) => IsA(item, Armor) || IsA(item, Vest);
        // Shoulder slot names are case-insensitive. No carrier ID, weight or class heuristics.
        static bool IsShoulderSlot(string name) => name is "shoulder_l" or "shoulder_r";

        // Read original slot metadata first. Never rewrite a normal attachment slot.
        foreach (var item in items.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Type != "Item" || item.Properties?.Slots == null) continue;
            var isHelmet = IsA(item, Headwear);
            var isVest = IsBodyCarrier(item);
            if (!isHelmet && !isVest) continue;
            bool heavyCarrier = cfg.FullHeavyArmCoverage && isVest && item.Properties.Slots.Any(s => IsShoulderSlot(s.Name?.ToLowerInvariant() ?? ""));
            foreach (var slot in item.Properties.Slots)
            {
                var name = slot.Name?.ToLowerInvariant() ?? "";
                bool shoulder = isVest && IsShoulderSlot(name);
                if (cfg.FullHeavyArmCoverage && shoulder) shoulderCarriers.Add(item.Id.ToString());
                foreach (var filter in slot.Properties?.Filters ?? [])
                {
                    var original = filter.ArmorColliders ?? [];
                    var plateGeometry = filter.ArmorPlateColliders?.Any() == true;
                    var actual = ArmorCandidates(filter);
                    var candidateZones = actual.SelectMany(id => items[id].Properties?.ArmorColliders ?? []).ToArray();
                    // Both shoulder slots cover BOTH arms. Update the linked insert templates too,
                    // because a slot-only override may not be used by the client's hit matching.
                    // Never add arm coverage to a shared chest plate template.
                    if (shoulder)
                    {
                        if (cfg.FullHeavyArmCoverage)
                        {
                            pendingSlots.Add((filter, Coverage.Arms, true));
                            shoulderInserts.UnionWith(actual);
                            armSlots++;
                            if (cfg.Verbose) logger.Info($"[Legacy Armor] Shoulder slot: {item.Name} ({item.Id}) / {slot.Name}; linked armor: {string.Join(", ", actual)}");
                            if (actual.Length == 0) logger.Warning($"[Legacy Armor] Shoulder slot {item.Name}/{slot.Name} has no resolved armor insert; only slot coverage updated.");
                        }
                        continue;
                    }
                    bool armSlot = Coverage.Intersects(original, Coverage.Arms) || Coverage.Intersects(candidateZones, Coverage.Arms);
                    bool neckSlot = Coverage.Intersects(original, Coverage.Neck) || name.Contains("neck");
                    bool torsoSlot = isVest && !armSlot && (Coverage.Intersects(original, Coverage.TorsoAny) || Coverage.Intersects(candidateZones, Coverage.TorsoAny) ||
                        (plateGeometry && (name.Contains("plate") || name.Contains("armor"))) ||
                        (actual.Length > 0 && !neckSlot && (name.Contains("plate") || name.Contains("soft_armor") || name.Contains("groin") || name.Contains("pelvis"))));
                    bool headSlot = isHelmet && (Coverage.Intersects(original, Coverage.HeadAny) || (actual.Length > 0 && name.StartsWith("helmet_", StringComparison.Ordinal)));
                    if (cfg.FullThoraxCoverage && torsoSlot)
                    {
                        // Only this carrier's slot gets arm coverage; shared plate templates stay torso-only.
                        pendingSlots.Add((filter, heavyCarrier ? Coverage.Expand(torso, Coverage.Arms) : torso, true));
                        if (heavyCarrier) heavyTorsoSlots++;
                        torsoInserts.UnionWith(actual);
                    }
                    else if (cfg.FullHelmetCoverage && headSlot)
                    {
                        pendingSlots.Add((filter, head, true));
                        headInserts.UnionWith(actual);
                    }
                }
            }
        }

        foreach (var item in items.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var p = item.Properties;
            if (item.Type != "Item" || p == null || !IsArmor(p)) continue;
            var id = item.Id.ToString();
            var original = p.ArmorColliders ?? [];
            bool isHelmet = IsA(item, Headwear) || headInserts.Contains(id);
            bool body = IsBodyCarrier(item) || IsA(item, Plate) || torsoInserts.Contains(id) || (IsA(item, Insert) && Coverage.Intersects(original, Coverage.TorsoAny));
            string[]? add = null;
            if (cfg.FullHeavyArmCoverage && shoulderInserts.Contains(id))
            {
                add = Coverage.Arms;
                armTemplates++;
                if (cfg.Verbose) logger.Info($"[Legacy Armor] Shoulder insert: {item.Name} ({id})");
            }
            else if (cfg.FullHelmetCoverage && (isHelmet || (cfg.FullFaceShieldCoverage && Coverage.Intersects(original, Coverage.HeadAny)))) add = head;
            else if (cfg.FullThoraxCoverage && body && (torsoInserts.Contains(id) || IsA(item, Plate) || Coverage.Intersects(original, Coverage.TorsoAny))) add = torso;
            if (add == null) continue;
            p.ArmorColliders = Coverage.Expand(original, add);
            // Treat the expanded plate as ordinary body-collider armor, not as a physical plate mesh.
            p.ArmorPlateColliders = Array.Empty<string>();
            itemsChanged++;
            if (cfg.Verbose) logger.Info($"[Legacy Armor] {item.Name}: {string.Join(", ", p.ArmorColliders)}");
        }
        foreach (var (filter, zones, clearPlate) in pendingSlots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            filter.ArmorColliders = Coverage.Expand(filter.ArmorColliders, zones);
            if (clearPlate) filter.ArmorPlateColliders = Array.Empty<string>();
            slotsChanged++;
        }
        logger.Info($"[Legacy Armor] Updated {itemsChanged} armor templates and {slotsChanged} armor slot filters. Shoulder carriers: {shoulderCarriers.Count}; shoulder slot filters: {armSlots}; shoulder insert templates: {armTemplates}; heavy torso slot filters: {heavyTorsoSlots}. Lower torso: {cfg.ProtectStomach}. Applies to players and bots.");
        if (cfg.FullHeavyArmCoverage && (armSlots == 0 || armTemplates == 0)) logger.Warning("[Legacy Armor] No shoulder slot filters or insert templates resolved; check slot names and game database.");
        if (cfg.FullHeavyArmCoverage && cfg.FullThoraxCoverage && heavyTorsoSlots == 0) logger.Warning("[Legacy Armor] No heavy-carrier torso filters updated; arm/chest parity may not work.");
        if (itemsChanged == 0 || slotsChanged == 0) logger.Warning("[Legacy Armor] Unexpectedly low coverage count. Check game version and other mods.");
        return Task.CompletedTask;
    }
}

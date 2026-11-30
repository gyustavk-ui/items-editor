using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace ItemsEditor;

public record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.alexeq.itemseditor";
    public string Name { get; init; } = "itemsEditor";
    public string Author { get; init; } = "AlexEQ";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new("1.2.0");
    public SemanticVersioning.Range SptVersion { get; init; } = new("~4.1.0");
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string License { get; init; } = "MIT";
    public bool HasPrepatcher { get; init; } = false;
}

// ---------- Конфиг (config.json лежит рядом с ItemsEditor.dll) ----------
public record ModConfig
{
    // false = мод ничего не меняет (удобно, если конфиг сломан)
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("slotRules")]
    public List<SlotRule> SlotRules { get; set; } = new();

    [JsonPropertyName("itemRules")]
    public List<ItemRule> ItemRules { get; set; } = new();
}

public record SlotRule
{
    [JsonPropertyName("note")]
    public string Note { get; set; } = "";

    // один предмет
    [JsonPropertyName("item")]
    public string Item { get; set; } = "";

    // или несколько предметов сразу (можно вместе с "item")
    [JsonPropertyName("items")]
    public List<string> Items { get; set; } = new();

    [JsonPropertyName("slot")]
    public string Slot { get; set; } = "";

    // "replace" (по умолчанию) - заменить весь список; "add" - добавить; "remove" - убрать указанные id
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "replace";

    [JsonPropertyName("ids")]
    public List<string> Ids { get; set; } = new();
}

public record ItemRule
{
    [JsonPropertyName("note")]
    public string Note { get; set; } = "";

    // конкретные предметы
    [JsonPropertyName("ids")]
    public List<string> Ids { get; set; } = new();

    // все предметы, лежащие под этими parent id (на любой глубине)
    [JsonPropertyName("parents")]
    public List<string> Parents { get; set; } = new();

    // "Ergonomics": "*1.5" (умножить) | 12 (заменить) | "+3" / "-3" (прибавить)
    [JsonPropertyName("stats")]
    public Dictionary<string, JsonElement> Stats { get; set; } = new();
}

[Injectable(TypePriority = OnLoadOrder.PostLoad + 1)]
public class ItemsEditorMod(
    ISptLogger<ItemsEditorMod> logger,
    ModHelper modHelper,
    TemplateTable templateTable) : IOnLoad
{
    private enum Op { Set, Mul, Add }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        ModConfig config;
        try
        {
            var modPath = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
            config = modHelper.GetJsonDataFromFile<ModConfig>(modPath, "config.json");
        }
        catch (Exception ex)
        {
            logger.Error("[itemsEditor] Не удалось прочитать config.json", ex);
            return Task.CompletedTask;
        }

        if (!config.Enabled)
        {
            logger.Info("[itemsEditor] выключен (enabled: false)");
            return Task.CompletedTask;
        }

        ApplySlotRules(config);
        ApplyItemRules(config);
        return Task.CompletedTask;
    }

    // ---------- Замена / добавление фильтров слотов ----------
    private void ApplySlotRules(ModConfig config)
    {
        var items = templateTable.Items;
        var applied = 0;

        foreach (var rule in config.SlotRules)
        {
            var targets = new List<string>(rule.Items);
            if (!string.IsNullOrWhiteSpace(rule.Item)) targets.Add(rule.Item);

            var newIds = new HashSet<MongoId>();
            foreach (var id in rule.Ids)
            {
                if (IsValidId(id))
                {
                    newIds.Add(new MongoId(id));
                }
                else
                {
                    logger.Warning($"[itemsEditor] Неверный id в списке ({rule.Slot}): '{id}'");
                }
            }

            var mode = (rule.Mode ?? "replace").Trim().ToLowerInvariant();
            var add = mode == "add";
            var remove = mode == "remove";

            foreach (var target in targets)
            {
                if (!IsValidId(target))
                {
                    logger.Warning($"[itemsEditor] Неверный id предмета: '{target}'");
                    continue;
                }

                if (!items.TryGetValue(new MongoId(target), out var item))
                {
                    logger.Warning($"[itemsEditor] Предмет не найден: {target}");
                    continue;
                }

                var slot = item.Properties?.Slots?.FirstOrDefault(s => s.Name == rule.Slot);
                if (slot == null)
                {
                    logger.Warning($"[itemsEditor] У предмета {target} нет слота '{rule.Slot}'");
                    continue;
                }

                slot.Properties ??= new SlotProperties();

                var first = slot.Properties.Filters?.FirstOrDefault() ?? new SlotFilter { Shift = 0 };
                if (add)
                {
                    var merged = new HashSet<MongoId>(first.Filter ?? new HashSet<MongoId>());
                    merged.UnionWith(newIds);
                    first.Filter = merged;
                }
                else if (remove)
                {
                    var left = new HashSet<MongoId>(first.Filter ?? new HashSet<MongoId>());
                    left.ExceptWith(newIds);
                    first.Filter = left;
                }
                else
                {
                    first.Filter = new HashSet<MongoId>(newIds);
                }
                slot.Properties.Filters = new List<SlotFilter> { first };

                applied++;
                logger.Success($"[itemsEditor] {target} / {rule.Slot}: {(add ? "добавлено" : remove ? "убрано" : "заменено на")} {newIds.Count} id");
            }
        }

        logger.Info($"[itemsEditor] Слотов изменено: {applied}");
    }

    // ---------- Правки характеристик ----------
    private void ApplyItemRules(ModConfig config)
    {
        var items = templateTable.Items;

        foreach (var rule in config.ItemRules)
        {
            var label = string.IsNullOrWhiteSpace(rule.Note) ? "(без note)" : rule.Note;

            var ops = new List<(string Stat, Op Op, double Value)>();
            foreach (var (name, el) in rule.Stats)
            {
                if (TryParseValue(el, out var op, out var val))
                {
                    ops.Add((name.Trim().ToLowerInvariant(), op, val));
                }
                else
                {
                    logger.Warning($"[itemsEditor] {label}: не понял значение для '{name}'");
                }
            }

            if (ops.Count == 0)
            {
                logger.Warning($"[itemsEditor] {label}: нет рабочих stats, правило пропущено");
                continue;
            }

            var targetIds = new HashSet<MongoId>();
            foreach (var id in rule.Ids)
            {
                if (IsValidId(id)) targetIds.Add(new MongoId(id));
                else logger.Warning($"[itemsEditor] {label}: неверный id '{id}'");
            }

            var targetParents = new HashSet<MongoId>();
            foreach (var id in rule.Parents)
            {
                if (IsValidId(id)) targetParents.Add(new MongoId(id));
                else logger.Warning($"[itemsEditor] {label}: неверный parent id '{id}'");
            }

            var matched = 0;
            foreach (var item in items.Values)
            {
                if (item.Type != "Item" || item.Properties == null) continue;

                var hit = targetIds.Contains(item.Id) || HasAncestor(items, item, targetParents);
                if (!hit) continue;

                matched++;
                foreach (var (stat, op, value) in ops)
                {
                    ApplyStat(item.Properties, stat, op, value, label);
                }
            }

            if (matched == 0)
            {
                logger.Warning($"[itemsEditor] {label}: подходящих предметов не найдено");
            }
            else
            {
                logger.Success($"[itemsEditor] {label}: изменено предметов: {matched}");
            }
        }
    }

    private void ApplyStat(TemplateItemProperties p, string stat, Op op, double value, string label)
    {
        switch (stat)
        {
            case "ergonomics":
                p.Ergonomics = CalcD(p.Ergonomics, op, value) ?? p.Ergonomics;
                break;
            case "recoil":
                p.Recoil = CalcD(p.Recoil, op, value) ?? p.Recoil;
                break;
            case "recoilforceup":
                p.RecoilForceUp = CalcD(p.RecoilForceUp, op, value) ?? p.RecoilForceUp;
                break;
            case "recoilforceback":
                p.RecoilForceBack = CalcD(p.RecoilForceBack, op, value) ?? p.RecoilForceBack;
                break;
            case "weight":
                p.Weight = CalcD(p.Weight, op, value) ?? p.Weight;
                break;
            case "damage":
                p.Damage = CalcD(p.Damage, op, value) ?? p.Damage;
                break;
            case "stackmaxsize":
                p.StackMaxSize = CalcI(p.StackMaxSize, op, value) ?? p.StackMaxSize;
                break;
            case "penetrationpower":
                p.PenetrationPower = CalcI(p.PenetrationPower, op, value) ?? p.PenetrationPower;
                break;
            case "firerate":
                p.BFirerate = CalcD(p.BFirerate, op, value) ?? p.BFirerate;
                break;
            default:
                logger.Warning($"[itemsEditor] {label}: неизвестный параметр '{stat}'");
                break;
        }
    }

    private static double? CalcD(double? cur, Op op, double v) => op switch
    {
        Op.Set => v,
        Op.Mul => cur.HasValue ? cur.Value * v : null,
        Op.Add => (cur ?? 0) + v,
        _ => null
    };

    private static int? CalcI(int? cur, Op op, double v)
    {
        var r = CalcD(cur, op, v);
        return r.HasValue ? (int)Math.Round(r.Value) : null;
    }

    private static bool TryParseValue(JsonElement el, out Op op, out double value)
    {
        op = Op.Set;
        value = 0;

        if (el.ValueKind == JsonValueKind.Number)
        {
            value = el.GetDouble();
            return true;
        }

        if (el.ValueKind != JsonValueKind.String) return false;

        var s = (el.GetString() ?? "").Trim().Replace(',', '.');
        if (s.Length == 0) return false;

        var numberPart = s;
        if (s[0] == '*')
        {
            op = Op.Mul;
            numberPart = s[1..];
        }
        else if (s[0] == '+')
        {
            op = Op.Add;
            numberPart = s[1..];
        }
        else if (s[0] == '-')
        {
            op = Op.Add; // строка "-3" = вычесть 3 (число -3 без кавычек = заменить на -3)
        }

        return double.TryParse(numberPart, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    // идём вверх по Parent и ищем совпадение
    private static bool HasAncestor(
        Dictionary<MongoId, TemplateItem> items,
        TemplateItem item,
        HashSet<MongoId> parents)
    {
        if (parents.Count == 0) return false;

        var cur = item.Parent;
        for (var depth = 0; depth < 32; depth++)
        {
            if (parents.Contains(cur)) return true;
            if (!items.TryGetValue(cur, out var next) || next.Parent == cur) return false;
            cur = next.Parent;
        }
        return false;
    }

    private static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && MongoId.IsValidMongoId(id);
}

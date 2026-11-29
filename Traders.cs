using System.Reflection;
using System.Text.Json.Serialization;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace ItemsEditor;

// traders.json лежит рядом с ItemsEditor.dll
public record TradersConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    // id торговцев, к которым применяются правила (остальные, в т.ч. модовые, не трогаем)
    [JsonPropertyName("traders")]
    public List<string> Traders { get; set; } = new();

    // убирать ли предметы с барахолки
    [JsonPropertyName("applyToFlea")]
    public bool ApplyToFlea { get; set; } = false;

    // 1 = как обычно, 0.3 = ассортимент Фенса примерно 30%
    [JsonPropertyName("fenceAssortScale")]
    public double FenceAssortScale { get; set; } = 1.0;

    // названия категорий (weaponsPistols и т.д.) или parent id предметов
    [JsonPropertyName("remove")]
    public List<string> Remove { get; set; } = new();

    // категории или parent id, которые НЕ убираются (например "magazines")
    [JsonPropertyName("keep")]
    public List<string> Keep { get; set; } = new();

    // id предметов, которые НЕ убираются, даже если входят в категорию
    [JsonPropertyName("exceptions")]
    public List<string> Exceptions { get; set; } = new();
}

[Injectable(TypePriority = OnLoadOrder.PostLoad + 1)]
public class TradersMod(
    ISptLogger<TradersMod> logger,
    ModHelper modHelper,
    TemplateTable templateTable,
    TradersTable tradersTable,
    RagfairConfig ragfairConfig,
    TraderConfig traderConfig) : IOnLoad
{
    private static readonly Dictionary<string, MongoId[]> Categories =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["weaponsPistols"] = [BaseClasses.PISTOL],
            ["weaponsShotguns"] = [BaseClasses.SHOTGUN],
            ["weaponsRevolvers"] = [BaseClasses.REVOLVER],
            ["weaponsOthers"] =
            [
                BaseClasses.ASSAULT_RIFLE, BaseClasses.ASSAULT_CARBINE, BaseClasses.SMG,
                BaseClasses.MACHINE_GUN, BaseClasses.MARKSMAN_RIFLE, BaseClasses.SNIPER_RIFLE,
                BaseClasses.GRENADE_LAUNCHER, BaseClasses.SPECIAL_WEAPON
            ],
            ["weaponsMelee"] = [BaseClasses.KNIFE],
            ["bodyArmor"] = [BaseClasses.ARMOR],
            ["armorPlates"] = [BaseClasses.ARMOR_PLATE],
            ["helmets"] = [BaseClasses.HEADWEAR],
            ["faceCovers"] = [BaseClasses.FACE_COVER],
            ["eyewear"] = [BaseClasses.VISORS],
            ["headsets"] = [BaseClasses.HEADPHONES],
            ["armbands"] = [BaseClasses.ARM_BAND],
            ["tacticalRigs"] = [BaseClasses.VEST],
            ["backpacks"] = [BaseClasses.BACKPACK],
            ["throwables"] = [BaseClasses.THROW_WEAP],
            ["weaponMods"] = [BaseClasses.MOD],
            ["magazines"] = [BaseClasses.MAGAZINE],
            ["secureContainers"] = [BaseClasses.MOB_CONTAINER],
            ["ammo"] = [BaseClasses.AMMO]
        };

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        TradersConfig cfg;
        try
        {
            var modPath = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
            cfg = modHelper.GetJsonDataFromFile<TradersConfig>(modPath, "traders.json");
        }
        catch (Exception ex)
        {
            logger.Info($"[traders] traders.json не прочитан, модуль выключен: {ex.Message}");
            return Task.CompletedTask;
        }

        if (!cfg.Enabled)
        {
            logger.Info("[traders] выключен (enabled: false)");
            return Task.CompletedTask;
        }

        ScaleFence(cfg.FenceAssortScale);

        // категории -> набор parent id
        var parents = ResolveCategories(cfg.Remove);
        var keepParents = ResolveCategories(cfg.Keep);

        var exceptions = new HashSet<MongoId>();
        foreach (var e in cfg.Exceptions)
        {
            if (MongoId.IsValidMongoId(e)) exceptions.Add(new MongoId(e));
            else logger.Warning($"[traders] Неверный id в exceptions: '{e}'");
        }

        if (parents.Count == 0)
        {
            return Task.CompletedTask;
        }

        // кэш: подпадает ли предмет под удаление
        var cache = new Dictionary<MongoId, bool>();
        bool ShouldRemove(MongoId tpl)
        {
            if (exceptions.Contains(tpl)) return false;
            if (cache.TryGetValue(tpl, out var known)) return known;
            var result = HasAncestor(tpl, parents) && !HasAncestor(tpl, keepParents);
            cache[tpl] = result;
            return result;
        }

        // торговцы
        foreach (var traderIdStr in cfg.Traders)
        {
            if (!MongoId.IsValidMongoId(traderIdStr))
            {
                logger.Warning($"[traders] Неверный id торговца: '{traderIdStr}'");
                continue;
            }

            if (!tradersTable.TryGetValue(new MongoId(traderIdStr), out var trader) || trader.Assort?.Items == null)
            {
                logger.Warning($"[traders] Торговец не найден или без ассортимента: {traderIdStr}");
                continue;
            }

            var assort = trader.Assort;
            var rootIds = new HashSet<string>();
            foreach (var item in assort.Items)
            {
                if (item.ParentId == "hideout" && ShouldRemove(item.Template))
                {
                    rootIds.Add(item.Id.ToString());
                }
            }

            // вместе с вложенными предметами (модули пресетов)
            var toRemove = new HashSet<string>(rootIds);
            var grew = true;
            while (grew)
            {
                grew = false;
                foreach (var item in assort.Items)
                {
                    if (item.ParentId != null && toRemove.Contains(item.ParentId) && toRemove.Add(item.Id.ToString()))
                    {
                        grew = true;
                    }
                }
            }

            assort.Items.RemoveAll(i => toRemove.Contains(i.Id.ToString()));
            foreach (var id in rootIds)
            {
                var key = new MongoId(id);
                assort.BarterScheme?.Remove(key);
                assort.LoyalLevelItems?.Remove(key);
            }

            logger.Info($"[traders] {traderIdStr}: убрано товаров {rootIds.Count}");
        }

        // барахолка
        if (cfg.ApplyToFlea)
        {
            var added = 0;
            foreach (var (id, item) in templateTable.Items)
            {
                if (item.Type == "Item" && ShouldRemove(id) && ragfairConfig.Dynamic.Blacklist.Custom.Add(id))
                {
                    added++;
                }
            }
            logger.Info($"[traders] барахолка: добавлено в чёрный список {added} предметов");
        }

        return Task.CompletedTask;
    }

    private HashSet<MongoId> ResolveCategories(List<string> entries)
    {
        var result = new HashSet<MongoId>();
        foreach (var entry in entries)
        {
            var name = entry.Trim();
            if (Categories.TryGetValue(name, out var ids))
            {
                foreach (var id in ids) result.Add(id);
            }
            else if (MongoId.IsValidMongoId(name))
            {
                result.Add(new MongoId(name));
            }
            else
            {
                logger.Warning($"[traders] Неизвестная категория: '{entry}'");
            }
        }
        return result;
    }

    private bool HasAncestor(MongoId tpl, HashSet<MongoId> parents)
    {
        if (parents.Count == 0) return false;
        var current = tpl;
        for (var depth = 0; depth < 32; depth++)
        {
            if (!templateTable.Items.TryGetValue(current, out var item)) return false;
            if (parents.Contains(item.Parent)) return true;
            if (item.Parent == current) return false;
            current = item.Parent;
        }
        return false;
    }

    private void ScaleFence(double scale)
    {
        if (scale <= 0 || Math.Abs(scale - 1.0) < 0.0001) return;

        var fence = traderConfig.Fence;
        fence.AssortSize = Math.Max(1, (int)Math.Round(fence.AssortSize * scale));

        fence.WeaponPresetMinMax.Min = Math.Max(1, (int)Math.Round(fence.WeaponPresetMinMax.Min * scale));
        fence.WeaponPresetMinMax.Max = Math.Max(fence.WeaponPresetMinMax.Min, (int)Math.Round(fence.WeaponPresetMinMax.Max * scale));

        fence.EquipmentPresetMinMax.Min = Math.Max(1, (int)Math.Round(fence.EquipmentPresetMinMax.Min * scale));
        fence.EquipmentPresetMinMax.Max = Math.Max(fence.EquipmentPresetMinMax.Min, (int)Math.Round(fence.EquipmentPresetMinMax.Max * scale));

        foreach (var key in fence.ItemTypeLimits.Keys.ToList())
        {
            fence.ItemTypeLimits[key] = Math.Max(1, (int)Math.Round(fence.ItemTypeLimits[key] * scale));
        }

        logger.Info($"[traders] Фенс: ассортимент x{scale}");
    }
}

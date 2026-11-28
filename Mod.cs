using System.Reflection;
using System.Text.Json.Serialization;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace SlotReplacer;

public record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.alex.slotreplacer";
    public string Name { get; init; } = "SlotReplacer";
    public string Author { get; init; } = "Alex";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new("1.0.0");
    public SemanticVersioning.Range SptVersion { get; init; } = new("~4.1.0");
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string License { get; init; } = "MIT";
    public bool HasPrepatcher { get; init; } = false;
}

// Конфиг: config.json лежит рядом с SlotReplacer.dll
public record ModConfig
{
    [JsonPropertyName("slotRules")]
    public List<SlotRule> SlotRules { get; set; } = new();
}

public record SlotRule
{
    // id предмета (ствола), у которого меняем слот
    [JsonPropertyName("item")]
    public string Item { get; set; } = "";

    // имя слота, например "mod_muzzle"
    [JsonPropertyName("slot")]
    public string Slot { get; set; } = "";

    // новый полный список разрешённых id (старый заменяется целиком)
    [JsonPropertyName("ids")]
    public List<string> Ids { get; set; } = new();
}

[Injectable(TypePriority = OnLoadOrder.PostLoad + 1)]
public class SlotReplacerMod(
    ISptLogger<SlotReplacerMod> logger,
    ModHelper modHelper,
    TemplateTable templateTable) : IOnLoad
{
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
            logger.Error("[SlotReplacer] Не удалось прочитать config.json", ex);
            return Task.CompletedTask;
        }

        var items = templateTable.Items;
        var applied = 0;

        foreach (var rule in config.SlotRules)
        {
            if (!IsValidId(rule.Item))
            {
                logger.Warning($"[SlotReplacer] Неверный id предмета: '{rule.Item}'");
                continue;
            }

            if (!items.TryGetValue(new MongoId(rule.Item), out var item))
            {
                logger.Warning($"[SlotReplacer] Предмет не найден: {rule.Item}");
                continue;
            }

            var slot = item.Properties?.Slots?.FirstOrDefault(s => s.Name == rule.Slot);
            if (slot == null)
            {
                logger.Warning($"[SlotReplacer] У предмета {rule.Item} нет слота '{rule.Slot}'");
                continue;
            }

            var newIds = new HashSet<MongoId>();
            foreach (var id in rule.Ids)
            {
                if (IsValidId(id))
                {
                    newIds.Add(new MongoId(id));
                }
                else
                {
                    logger.Warning($"[SlotReplacer] Неверный id в списке ({rule.Item}/{rule.Slot}): '{id}'");
                }
            }

            slot.Properties ??= new SlotProperties();

            // Берём первый существующий блок filters (чтобы сохранить Shift и пр.), заменяем в нём Filter
            var first = slot.Properties.Filters?.FirstOrDefault() ?? new SlotFilter { Shift = 0 };
            first.Filter = newIds;
            slot.Properties.Filters = new List<SlotFilter> { first };

            applied++;
            logger.Success($"[SlotReplacer] {rule.Item} / {rule.Slot}: заменено на {newIds.Count} id");
        }

        logger.Info($"[SlotReplacer] Применено правил: {applied} из {config.SlotRules.Count}");
        return Task.CompletedTask;
    }

    private static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && MongoId.IsValidMongoId(id);
}

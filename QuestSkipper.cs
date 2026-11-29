using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils.Json;

namespace ItemsEditor;

// Пропуск квестов по списку из quests.json:
//   "ID_КВЕСТА": 0       -> условие "уровень торговца 1" (надпись "Пропустить")
//   "ID_КВЕСТА": 50000   -> условие "передать 50 000 рублей"
[Injectable(TypePriority = OnLoadOrder.PostLoad + 1)]
public class QuestSkipperMod(
    ISptLogger<QuestSkipperMod> logger,
    ModHelper modHelper,
    TemplateTable templateTable,
    LocaleTable localeTable) : IOnLoad
{
    private const string RoublesTpl = "5449016a4bdc2d6f028b456f";

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        Dictionary<string, double>? rules;
        try
        {
            var modPath = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
            rules = modHelper.GetJsonDataFromFile<Dictionary<string, double>>(modPath, "quests.json");
        }
        catch (Exception ex)
        {
            logger.Warning($"[itemsEditor] quests.json не прочитан, пропуск квестов выключен: {ex.Message}");
            return Task.CompletedTask;
        }

        if (rules == null || rules.Count == 0)
        {
            return Task.CompletedTask;
        }

        // id условия -> (русский текст, английский текст)
        var texts = new Dictionary<string, (string Ru, string En)>();
        var changed = 0;

        foreach (var (questId, amount) in rules)
        {
            if (string.IsNullOrWhiteSpace(questId) || !MongoId.IsValidMongoId(questId))
            {
                logger.Warning($"[itemsEditor] Квест: неверный id '{questId}'");
                continue;
            }

            if (!templateTable.Quests.TryGetValue(new MongoId(questId), out var quest))
            {
                logger.Warning($"[itemsEditor] Квест не найден: {questId}");
                continue;
            }

            // стабильный id условия (не меняется между запусками, чтобы прогресс сдачи не терялся)
            var conditionId = StableId($"itemsEditor:quest:{questId}");

            QuestCondition condition;
            if (amount <= 0)
            {
                condition = new QuestCondition
                {
                    Id = new MongoId(conditionId),
                    Index = 0,
                    ParentId = string.Empty,
                    DynamicLocale = false,
                    VisibilityConditions = [],
                    CompareMethod = ">=",
                    Target = new ListOrT<string>(null, quest.TraderId.ToString()),
                    Value = 1,
                    ConditionType = "TraderLoyalty"
                };
                texts[conditionId] = ("Пропустить", "Skip");
            }
            else
            {
                condition = new QuestCondition
                {
                    Id = new MongoId(conditionId),
                    Index = 0,
                    ParentId = string.Empty,
                    DynamicLocale = false,
                    VisibilityConditions = [],
                    Target = new ListOrT<string>([RoublesTpl], null),
                    Value = amount,
                    MinDurability = 0,
                    MaxDurability = 100,
                    DogtagLevel = 0,
                    OnlyFoundInRaid = false,
                    IsEncoded = false,
                    ConditionType = "HandoverItem"
                };
                var n = amount.ToString("N0", CultureInfo.InvariantCulture).Replace(",", " ");
                texts[conditionId] = ($"Передать {n} руб.", $"Give {n} RUB");
            }

            quest.Conditions.AvailableForFinish = [condition];
            changed++;
        }

        AddLocaleTexts(texts);

        logger.Info($"[itemsEditor] Квестов изменено: {changed} из {rules.Count}");
        return Task.CompletedTask;
    }

    // русский текст для "ru", английский для всех остальных языков
    private void AddLocaleTexts(Dictionary<string, (string Ru, string En)> texts)
    {
        if (texts.Count == 0) return;

        foreach (var lang in localeTable.Global.Keys.ToList())
        {
            var isRu = string.Equals(lang, "ru", StringComparison.OrdinalIgnoreCase);
            localeTable.Global[lang].AddTransformer(localeData =>
            {
                if (localeData != null)
                {
                    foreach (var (id, t) in texts)
                    {
                        localeData[id] = isRu ? t.Ru : t.En;
                    }
                }
                return localeData;
            });
        }
    }

    private static string StableId(string seed)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(seed));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}

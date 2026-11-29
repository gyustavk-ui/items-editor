using System.Reflection;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.ItemEvent;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;

namespace ItemsEditor;

// Квесты из quests.json после принятия сразу получают статус "можно сдать" (AvailableForFinish).
// quests.json: список id (можно и в виде "id": число, число игнорируется).
[Injectable(TypePriority = OnLoadOrder.Preload)]
public class QuestSkipperMod(
    ISptLogger<QuestSkipperMod> logger,
    ModHelper modHelper) : IOnLoad
{
    public static readonly HashSet<MongoId> SkipIds = new();
    public static ISptLogger<QuestSkipperMod>? Log;

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        Log = logger;

        try
        {
            var modPath = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
            var data = modHelper.GetJsonDataFromFile<JsonElement>(modPath, "quests.json");

            var ids = new List<string>();
            if (data.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in data.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String) ids.Add(el.GetString() ?? "");
                }
            }
            else if (data.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in data.EnumerateObject()) ids.Add(prop.Name);
            }

            foreach (var id in ids)
            {
                if (!string.IsNullOrWhiteSpace(id) && MongoId.IsValidMongoId(id))
                {
                    SkipIds.Add(new MongoId(id));
                }
                else
                {
                    logger.Warning($"[itemsEditor] Квест: неверный id '{id}'");
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warning($"[itemsEditor] quests.json не прочитан, пропуск квестов выключен: {ex.Message}");
            return Task.CompletedTask;
        }

        new AcceptQuestPatch().Enable();
        logger.Info($"[itemsEditor] Квестов в списке пропуска: {SkipIds.Count}");
        return Task.CompletedTask;
    }
}

public class AcceptQuestPatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod()
    {
        return typeof(QuestController).GetMethod(nameof(QuestController.AcceptQuest))!;
    }

    // Имена параметров должны совпадать с оригинальным методом AcceptQuest
    [PatchPostfix]
    public static void Postfix(
        PmcData pmcData,
        AcceptQuestRequestData acceptedQuest,
        MongoId sessionID,
        ItemEventRouterResponse __result)
    {
        try
        {
            if (!QuestSkipperMod.SkipIds.Contains(acceptedQuest.QuestId)) return;

            var quest = pmcData.Quests?.FirstOrDefault(q => q.QId == acceptedQuest.QuestId);
            if (quest == null) return;

            quest.Status = QuestStatusEnum.AvailableForFinish;
            quest.StatusTimers[QuestStatusEnum.AvailableForFinish] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            if (__result.ProfileChanges.TryGetValue(sessionID, out var changes))
            {
                changes.QuestsStatus ??= new List<QuestStatus>();
                if (!changes.QuestsStatus.Contains(quest))
                {
                    changes.QuestsStatus.Add(quest);
                }
            }

            QuestSkipperMod.Log?.Info($"[itemsEditor] Квест {acceptedQuest.QuestId}: статус AvailableForFinish");
        }
        catch (Exception ex)
        {
            QuestSkipperMod.Log?.Warning($"[itemsEditor] Ошибка пропуска квеста: {ex.Message}");
        }
    }
}

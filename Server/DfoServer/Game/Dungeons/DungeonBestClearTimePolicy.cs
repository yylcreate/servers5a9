namespace DfoServer.Game.Dungeons;

internal readonly record struct DungeonBestClearTimeRecord(uint BestClearTimeMilliseconds, bool IsNewRecord);

internal readonly record struct DungeonPlayResultMember(ushort ActorId, uint BestClearTimeMilliseconds, bool IsNewRecord);

// 正式副本最佳通关时间与新纪录标识规则：
// 按 (character_id, dungeon_id, difficulty) 持久化正式副本最快通关毫秒数；
// 明确排除主线缩减路线（RouteQuestId > 0）、任务回放、练习、教程、修炼场、职业体验、模拟战、团本及无普通结果页或特殊战役模式。
internal static class DungeonBestClearTimePolicy
{
    public static bool Applies(DungeonEntryPlan entry, bool evildomWar = false, bool strongway2019 = false) =>
        !evildomWar && !strongway2019 &&
        entry.IsOrdinary &&
        entry.RouteQuestId == 0 &&
        !entry.IsPractice &&
        !entry.IsTutorial &&
        !entry.IsQuestReplay &&
        !entry.IsTrainingRoom &&
        !entry.IsClassExperience &&
        entry.MockBattle is null &&
        entry.RaidEntry is null &&
        !entry.IsAltar &&
        !entry.IsDespair &&
        !entry.IsTagSystem &&
        !entry.IsRevisedBeast &&
        entry.LostLand is null &&
        !entry.IsTournament &&
        !entry.IsCosmo &&
        !entry.Maze.IsGriefTower &&
        !entry.IsBossRush &&
        !entry.SuppressOrdinaryResultBoard &&
        entry.EvildomWarMode is null &&
        !entry.IsEvildomWarHidden &&
        entry.Strongway2019TimeLimitSeconds is null;
}

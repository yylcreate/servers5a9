using DfoServer.Game.Characters;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Dungeons;

// 原选角中的一次入场选择；重试复用迷宫和替换规则，未完成前轮希望任务时原子替换原接取身份。
internal sealed record OperationHopeAdmission(OperationHopeCatalog Catalog, int MazeOrdinal,
    ActiveMainQuest Acceptance, long SourceRevision, ActiveMainQuest? PreviousAcceptance = null);

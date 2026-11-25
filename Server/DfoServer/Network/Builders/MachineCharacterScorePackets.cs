using System.Globalization;
using System.Text;
using DfoServer.Game.Characters;

namespace DfoServer.Network.Builders;

// 本服客户端扩展的机器文本合同；任何无效字段拒绝，不能截断后伪作有效帧。
internal static class MachineCharacterScorePackets
{
    internal const string Title = "CP_SCORE/1";
    internal const string CombatTitle = "CP_SCORE/2";
    // 兼容旧查询语法。新版使用 24 个随机十六进制字符；旧端偶然命中前缀时仍可接收随后发送的旧帧。
    internal const string CombatDetailsNoncePrefix = "95c502d1";
    internal const string CombatReworkNoncePrefix = "95c503d2";
    internal static bool Nonce(string value) => value.Length == 32 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    static bool Token(string value, int maximum) => value.Length is > 0 && value.Length <= maximum &&
        value.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '/' or '-');

    internal static byte[] Build(string nonce, ushort characterId, long revision, string profile, string version,
        string status, int? score, bool capped, int ttlMs)
    {
        if (!Nonce(nonce) || revision < 0 || !Token(profile, 48) || !Token(version, 32) || ttlMs is < 1 or > 10000 ||
            status is not ("complete" or "partial" or "unrated") ||
            (status == "unrated" ? score is not null || capped : score is null or < 0))
            throw new InvalidDataException("机器评分字段不满足版本1合同");
        string text = string.Join('|', "1", nonce, characterId.ToString(CultureInfo.InvariantCulture),
            revision.ToString(CultureInfo.InvariantCulture), profile, version, status,
            score?.ToString(CultureInfo.InvariantCulture) ?? "-", capped ? "1" : "0", ttlMs.ToString(CultureInfo.InvariantCulture));
        if (text.Length > ServerNoticePackets.BodyMaxBytes) throw new InvalidDataException("机器评分帧超限");
        var body = ServerNoticePackets.Build(Title, text, out bool truncated);
        if (truncated) throw new InvalidDataException("机器评分帧不得截断");
        return body;
    }

    // 版本2：官方风格战斗力乘区；百分比字段为基点（1% = 100），grade 为 0..9 段位序号。
    // 2|nonce|charId|rev|cp-official|v1|status|total|base|white_bp|yellow_bp|crit_bp|equip_bp|grade|ttl
    internal static byte[] BuildCombat(string nonce, ushort characterId, long revision, string status, int total, int baseScore,
        int whiteBp, int yellowBp, int critBp, int equipBp, int grade, int ttlMs, CombatPowerBreakdown? breakdown = null,
        string profession = "", byte level = 0, CombatPowerRework? rework = null)
    {
        if (!Nonce(nonce) || revision < 0 || ttlMs is < 1 or > 10000 || status is not ("complete" or "partial") ||
            total < 0 || baseScore < 0 || whiteBp < 0 || yellowBp < 0 || critBp < 0 || equipBp < 0 || grade is < 0 or > 9)
            throw new InvalidDataException("机器战斗力字段不满足版本2合同");
        string I(long v) => v.ToString(CultureInfo.InvariantCulture);
        string text;
        if (rework is not null && (breakdown is null || !nonce.StartsWith(CombatReworkNoncePrefix, StringComparison.Ordinal)))
            throw new InvalidDataException("战斗力重构扩展需要专用 nonce 与拆分字段");
        if (breakdown is { } split)
        {
            if (split.YellowBp < 0 || split.YellowExtraBp < 0 || split.CritDamageBp < 0 ||
                split.CritExtraBp < 0 || split.EquipmentBp < 0 || split.SkillAttackBp < 0)
                throw new InvalidDataException("机器战斗力明细存在负值");
            string job = profession.Length is > 0 and <= 24 && level != 0 &&
                !profession.Any(c => char.IsControl(c) || char.IsSurrogate(c))
                ? Convert.ToHexString(Encoding.Unicode.GetBytes(profession)) : "-";
            text = string.Join('|', rework is null ? "2d" : "2r", nonce, I(characterId), I(revision), CombatPowerScore.Profile,
                rework is null ? CombatPowerScore.Version : CombatPowerScore.ReworkVersion, status,
                I(total), I(baseScore), I(whiteBp), I(split.YellowBp),
                I(split.CritDamageBp), I(split.EquipmentBp), I(grade), I(ttlMs), I(split.YellowExtraBp),
                I(split.CritExtraBp), I(split.SkillAttackBp), job, I(level));
            if (rework is not null)
            {
                int[] extra = [rework.EquipmentPoints, rework.TalismanPoints, rework.RunePoints, rework.FinalDamageBp,
                    rework.ElementalWhiteBp, rework.Physical, rework.Magical, rework.Independent, rework.Strength,
                    rework.Intelligence, rework.Element, rework.PhysicalCritBp, rework.MagicalCritBp, rework.AvatarPoints,
                    rework.PhysicalRateBp, rework.MagicalRateBp, rework.IndependentRateBp, rework.StrengthRateBp, rework.IntelligenceRateBp];
                if (extra.Any(value => value < 0) || rework.AvatarPoints > rework.EquipmentPoints ||
                    rework.PhysicalCritBp > 10000 || rework.MagicalCritBp > 10000)
                    throw new InvalidDataException("战斗力重构明细超限");
                text += "|" + string.Join('|', extra.Select(value => I(value)));
            }
        }
        else
            text = string.Join('|', "2", nonce, I(characterId), I(revision), CombatPowerScore.Profile,
                CombatPowerScore.Version, status, I(total), I(baseScore), I(whiteBp), I(yellowBp), I(critBp), I(equipBp),
                I(grade), I(ttlMs));
        if (text.Length > ServerNoticePackets.BodyMaxBytes) throw new InvalidDataException("机器战斗力帧超限");
        var body = ServerNoticePackets.Build(CombatTitle, text, out bool truncated);
        if (truncated) throw new InvalidDataException("机器战斗力帧不得截断");
        return body;
    }
}

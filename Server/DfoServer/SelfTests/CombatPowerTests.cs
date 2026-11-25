using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using PvfLib;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 官方风格战斗力（cp-official/v1）：乘区公式、段位、CP_SCORE/2 合同与真实PVF词条普查。
internal static class CombatPowerTests
{
    const string Nonce = "0123456789abcdef0123456789abcdef";

    static CharacterStats Level(short strength10, short intelligence10) =>
        new(0, 0, strength10, 0, intelligence10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    public static void RunCore()
    {
        int before = Count;
        var templates = new Dictionary<int, ItemTemplate>
        {
            [1] = new(1, ItemKind.Equipment, 12, 95, 30, 1, 0, 4, 0, "[free]", ushort.MaxValue, 0, "weapon"),
            [2] = new(2, ItemKind.Equipment, 13, 95, 30, 1, 0, 2, 0, "[free]", ushort.MaxValue, 0, "title"),
        };
        var effects = new Dictionary<int, ImmutableArray<CombatEffectRow>>
        {
            [1] = [new("separate attack", "+", "", 1000), new("physical attack", "+", "", 100),
                new("unique increase damage", "%", "", 20), new("unique increase damage", "%", "", 30),
                new("add absolute damage buff", "%", "all", 20), new("add absolute damage buff", "%", "fire", 10),
                new("fire attack", "+", "", 100), new("physical critical hit", "+", "", 50),
                new("unique increase critical damage", "%", "", 50), new("add increase critical damage", "%", "", 10),
                new("skill attack bonus rate", "%", "", 10), new("all attack bonus rate", "%", "", 5)],
            [2] = [new("add increase damage", "%", "", 8), new("unique increase damage", "%", "", 15)],
        };
        using (var f = new CharacterScoreNoticeTests.Fixture())
        {
            var capture = f.Session.CaptureCharacterScoreNotice("notice", "NoticeHero");
            var snapshot = capture.Snapshot;
            CombatPowerResult Run(Func<int, ImmutableArray<CombatEffectRow>> read, CharacterStats? level) =>
                CombatPowerScore.Calculate(snapshot, level, id => templates[id], read,
                    (_, _) => throw new InvalidDataException("无附魔"), _ => null, _ => []);
            var r = Run(id => effects[id], Level(1000, 0));
            // base = (1000+1)×(1+200/250)×(1.05+0.0045×100)×(1+0.5×53%)÷1.5 = 2279.277
            // 白字 20+10×1.5=35%；黄字 max(30,15)+8=38%；爆伤 50+10=60%；装备 (1+(2.5+1+3.1(+31强化)+5)%)×1.1−1=22.76%
            That(r.BaseScore == 2279 && r.WhiteBp == 3500 && r.YellowBp == 3800 && r.CritDamageBp == 6000 && r.EquipmentBp == 2276,
                "乘区：白字累加、黄字/爆伤取最高另加追加、装备含稀有度/所攻/技攻：" + r);
            That(r.Breakdown == new CombatPowerBreakdown(3000, 800, 5000, 1000, 1160, 1000),
                "面板拆开黄追、爆追、技攻后，旧乘区与总战力仍相同");
            That(r.Total == 8340 && r.Grade == 1 && r.GradeName == "开拓" && !r.Partial && r.MainStat == 200 && r.Attack == 1000 &&
                r.CritRate == 53 && r.Element == 100, "总战力=基础×四乘区，段位与中间量");
            That(r.CharacterId == snapshot.Equipment.CharacterId && r.CharacterRevision == snapshot.Equipment.CharacterRevision &&
                r.ObservedAt == snapshot.Equipment.ObservedAt, "战力结果绑定快照身份");
            // 三颗恍惚对应项链、手镯、戒指。宿主属性、宝珠乘区、套装档位分别可追溯。
            int[] cards = [490017007, 490017008, 490017009];
            int[] donors = [100300733, 100312425, 100322294];
            InventoryItem WithBead(int index, int card, short? slot = null) =>
                new(100 + index, new(InventoryListType.Equipment, slot ?? (short)(19 + index)),
                    new(1000 + index, ItemKind.Equipment, 1) { EnchantCardId = card });
            CombatPowerResult Beads(InventoryItem[] jewelry, int nativePieces = 0) =>
                CombatPowerScore.Calculate(snapshot with { Worn = [.. snapshot.Worn, .. jewelry] }, Level(1000, 0),
                    id => templates.GetValueOrDefault(id) ?? templates[2],
                    id => id == 1 ? [new("separate attack", "+", "", 1000)] :
                        donors.Contains(id) ? [new("physical attack", "%", "", 10), new("separate attack", "%", "", 20),
                            new("add increase critical damage", "%", "", 3), new("fire attack", "+", "", 500),
                            new("physical attack", "+", "", 500), new("separate attack", "+", "", 500)] : [],
                    (card, _) => cards.Contains(card) ? [new("physical attack", "%", "", 10),
                        new("equipment physical attack", "+", "", 500)] : [],
                    id => id >= 1000 && id < 1000 + nativePieces ? 12594 : null,
                    id => id == 12594
                        ? [new(2, [new("add increase damage", "%", "", 7)]),
                           new(3, [new("add absolute damage buff", "%", "all", 15)])] : []);
            var baseJewelry = Beads([WithBead(0, 0), WithBead(1, 0), WithBead(2, 0)]);
            var single = Beads([WithBead(0, cards[0]), WithBead(1, 0), WithBead(2, 0)]);
            var wrongSlot = Beads([WithBead(0, cards[1]), WithBead(1, 0), WithBead(2, 0)]);
            var full = Beads([WithBead(0, cards[0]), WithBead(1, cards[1]), WithBead(2, cards[2])]);
            var removed = Beads([WithBead(0, cards[0]), WithBead(1, cards[1]), WithBead(2, 0)]);
            var realTwo = Beads([WithBead(0, cards[0]), WithBead(1, cards[1]), WithBead(2, cards[2])], 2);
            var realThree = Beads([WithBead(0, cards[0]), WithBead(1, cards[1]), WithBead(2, cards[2])], 3);
            That(!single.Partial && single.MainStat == 110 && single.Attack == 1200 &&
                single.CritDamageBp == 300 && single.Element == 0 && single.EquipmentBp == baseJewelry.EquipmentBp,
                "单件史诗宝珠只贡献百分比力智、三攻和伤害词条");
            That(single.Breakdown.CritExtraBp == 300 && single.Breakdown.EquipmentBp == baseJewelry.Breakdown.EquipmentBp,
                "宝珠用于独立爆追明细且不重复增加装备分");
            That(wrongSlot.Total == baseJewelry.Total && wrongSlot.EquipmentBp == baseJewelry.EquipmentBp, "史诗宝珠来源不匹配当前穿戴槽时无额外收益");
            That(full.WhiteBp == 1500 && full.YellowBp == 700 && full.CritDamageBp == 900 &&
                full.EquipmentBp == baseJewelry.EquipmentBp, "三件宝珠达成套装但不重复发装备分");
            That(removed.WhiteBp == 0 && removed.YellowBp == 0 && removed.Attack == 1400,
                "换掉一颗立即移除附珠套装档位与该件乘区");
            That(realTwo.YellowBp == 700 && realTwo.WhiteBp == 1500 &&
                realTwo.EquipmentBp == baseJewelry.EquipmentBp + 200,
                "真装已激活档位只计一次，宝珠补齐剩余档位");
            That(realThree.YellowBp == 700 && realThree.WhiteBp == 1500 &&
                realThree.EquipmentBp == baseJewelry.EquipmentBp + 500,
                "穿戴套装齐套时由原套装负责全部档位");
            // 使用真实 token 文档与 metadata 入口，覆盖普通叠加、条件阶梯和 type2 精度。
            var strings = new List<string>();
            string Resolve(int index) => strings[index];
            PvfToken Text(string value, byte type = 6)
            {
                strings.Add(value);
                return new(type, strings.Count - 1);
            }
            PvfToken Tag(string name) => Text("[" + name + "]", 3);
            PvfToken N(int value) => new(0, value);
            PvfToken F(float value) => new(2, BitConverter.SingleToInt32Bits(value));
            CombatPowerResult Parsed(params PvfToken[] tokens)
            {
                var document = new PvfTokenDocument(tokens, Resolve);
                var catalog = new CharacterInvestmentMetadataCatalog(_ => document, Resolve,
                    new Dictionary<int, string> { [1] = "test.equ" }, new Dictionary<int, string>());
                return Run(id => id == 1 ? catalog.ReadCombatEffects(id) : [], Level(1000, 0));
            }
            var ordinary = Parsed(Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), N(10),
                Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), N(20),
                Tag("stat"), Text("skill attack bonus rate"), Text("%"), N(10),
                Tag("stat"), Text("skill attack bonus rate"), Text("%"), N(20),
                Tag("stat"), Text("add increase damage"), Text("%"), N(10),
                Tag("stat"), Text("add increase damage"), Text("%"), N(20),
                Tag("stat"), Text("add increase critical damage"), Text("%"), N(10),
                Tag("stat"), Text("add increase critical damage"), Text("%"), N(20),
                Tag("physical attack"), N(10), Tag("physical attack"), N(20));
            That(!ordinary.Partial && ordinary.WhiteBp == 3000 && ordinary.YellowBp == 3000 &&
                ordinary.CritDamageBp == 3000 && ordinary.MainStat == 130 && ordinary.EquipmentBp == 4071,
                "普通白字/黄追/爆追/根声明累加，独立技攻1.1×1.2");
            var conditional = Parsed(Tag("stat by condition"), Text("skill attack bonus rate"), Text("%"), N(10),
                Tag("stat by condition"), Text("skill attack bonus rate"), Text("%"), N(20),
                Tag("if"), Tag("then"),
                Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), N(10),
                Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), N(20),
                Tag("/then"), Tag("/if"),
                Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), N(5));
            That(!conditional.Partial && conditional.WhiteBp == 2500 && conditional.EquipmentBp == 2792,
                "条件阶梯最高档与普通词条独立叠加");
            That(Parsed(Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), F(10.5f)).WhiteBp == 1050,
                "metadata type2的10.5%保留为1050bp");
            That(!Parsed(Tag("add absolute damage buff"), N(-1), Text("fire"), Text("+"), N(50000)).Partial &&
                Parsed(Tag("add absolute damage buff"), N(-1), Text("fire"), Text("+"), N(50000)).WhiteBp == 0,
                "真实PVF固定追加伤害+合法但不计百分比白字");
            var huge = Run(_ => [new("add increase damage", "%", "", int.MaxValue),
                new("unique increase damage", "%", "", int.MaxValue),
                new("add increase critical damage", "%", "", int.MaxValue),
                new("unique increase critical damage", "%", "", int.MaxValue),
                new("all attack bonus rate", "%", "", int.MaxValue)], Level(1000, 0));
            That(!huge.Partial && huge.YellowBp == int.MaxValue && huge.CritDamageBp == int.MaxValue &&
                huge.EquipmentBp == int.MaxValue && huge.Total == int.MaxValue, "跨物品超大累加最终封顶，不整数溢出");
            foreach (var tokens in new PvfToken[][]
            {
                [Tag("physical attack")],
                [Tag("physical attack"), Text("bad"), N(1)],
                [Tag("stat"), Text("skill attack bonus rate"), Text("%")],
                [Tag("stat"), Text("skill attack bonus rate"), Text("bad"), N(10)],
                [Tag("unique increase damage"), N(-1), Text("%")],
                [Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), Text("bad")],
                [Tag("add absolute damage buff"), N(-1), Text("unknown"), Text("%"), N(10)],
                [Tag("stat"), Text("all attack bonus rate"), Text("%"), F(float.NaN)],
                [Tag("stat"), Text("all attack bonus rate"), Text("%"), F(float.PositiveInfinity)]
            })
            {
                var invalid = Parsed(tokens);
                That(invalid.Partial && invalid.Notes.Any(n => n.EndsWith("/unavailable", StringComparison.Ordinal)),
                    "已识别坏词条经metadata标partial并记来源");
                byte[]? partialBody = null;
                CharacterScoreProjection.Send(f.Session, capture, f.Calculate, _ => null,
                    (_, body, _, _) => { partialBody = body; return true; }, Nonce, _ => invalid);
                That(Encoding.ASCII.GetString(partialBody!).Contains("|partial|", StringComparison.Ordinal), "坏词条真实投影回包partial");
            }
            That(!Parsed(Tag("stat"), Text("unknown stat"), Text("bad")).Partial, "未知stat名称仍忽略");
            var missing = Run(id => id == 2 ? throw new InvalidDataException("坏脚本") : effects[id], null);
            That(missing.Partial && missing.Notes.Any(n => n.Contains("/unavailable", StringComparison.Ordinal)) &&
                missing.Notes.Contains("level_stats_unavailable") && missing.YellowBp == 3000, "坏脚本/缺等级属性标记partial，不伪作完整");
            byte[]? sent = null;
            CharacterScoreProjection.Send(f.Session, capture, f.Calculate, _ => null,
                (_, body, _, _) => { sent = body; return true; }, Nonce, _ => r);
            int title = BinaryPrimitives.ReadInt32LittleEndian(sent!);
            That(Encoding.ASCII.GetString(sent!, 4, title) == "CP_SCORE/2", "版本2使用独立标题");
            string text = Encoding.ASCII.GetString(sent!, 8 + title, BinaryPrimitives.ReadInt32LittleEndian(sent.AsSpan(4 + title)));
            var fields = text.Split('|');
            That(fields.Length == 15 && fields[0] == "2" && fields[4] == "cp-official" && fields[5] == "v1" && fields[6] == "complete" &&
                fields[7] == "8340" && fields[8] == "2279" && fields[9] == "3500" && fields[13] == "1", "真实投影输出15段战力正文");
            bool rejected = false;
            try
            {
                CharacterScoreProjection.Send(f.Session, capture, f.Calculate, _ => null, (_, _, _, _) => true, Nonce,
                    _ => r with { CharacterRevision = r.CharacterRevision + 1 });
            }
            catch (InvalidDataException) { rejected = true; }
            That(rejected, "战力身份不符拒绝发送");

            var revised = CheckReworked(snapshot, templates);
            CheckHighestElementWhite(snapshot, templates);
            CheckStaticConditionDamage(snapshot, templates);
            string reworkNonce = MachineCharacterScorePackets.CombatReworkNoncePrefix + Nonce[8..];
            var frames = new List<byte[]>();
            var report = CharacterScoreProjection.Send(f.Session, capture, f.Calculate, _ => null,
                (opcode, payload, action, current) =>
                {
                    That(opcode == 1709 && action == "character_score_notice" && current(), "新版帧沿原会话守卫投递");
                    frames.Add(payload);
                    return true;
                }, reworkNonce, _ => r, _ => revised with { Profession = "黑暗君主" });
            That(report.Status == "queued" && frames.Count == 2, "新版请求一次回新版明细和兼容正文");
            var updated = Body(frames[0]).Split('|');
            var compatible = Body(frames[1]).Split('|');
            That(updated.Length == 39 && updated[0] == "2r" && updated[1] == reworkNonce && updated[2] == fields[2] &&
                updated[3] == fields[3] && updated[4] == "cp-official" && updated[5] == "v2" && updated[6] == "complete" &&
                updated[7] == "20792" && updated[8] == "619" && updated[9] == "3500" && updated[10] == "3200" &&
                updated[11] == "2000" && updated[12] == "75171" &&
                updated[15] == "1700" && updated[16] == "900" && updated[17] == "2360" &&
                updated[18] == "D19E97661B543B4E" && updated[19] == "95" &&
                updated[20] == "4650" && updated[21] == "2450" && updated[22] == "600" && updated[23] == "500" &&
                updated[24] == "2000" && updated[31] == "5300" && updated[33] == "250" && updated[34] == "2000" &&
                updated[35] == "0" && updated[36] == "0" && updated[37] == "1000" && updated[38] == "0", "新版正文逐项绑定已选角色与计分来源");
            That(compatible.Length == 15 && compatible[0] == "2" && compatible[1] == reworkNonce &&
                compatible[5] == "v1" && compatible[7] == "8340", "旧正文保持 v1 计分与原字段");
        }
        That(CombatPowerScore.GradeOf(0) == 0 && CombatPowerScore.GradeOf(3499) == 0 && CombatPowerScore.GradeOf(72697) == 5 && CombatPowerScore.GradeOf(85000) == 6 &&
            CombatPowerScore.GradeOf(179999) == 6 && CombatPowerScore.GradeOf(180000) == 7 &&
            CombatPowerScore.GradeOf(279999) == 7 && CombatPowerScore.GradeOf(280000) == 8 &&
            CombatPowerScore.GradeOf(379999) == 8 && CombatPowerScore.GradeOf(380000) == 9 &&
            CombatPowerScore.GradeNames.Length == 10, "段位门槛边界");
        That(CombatPowerScore.GradeOf(3099, true) == 0 && CombatPowerScore.GradeOf(3100, true) == 1 &&
            CombatPowerScore.GradeOf(8100, true) == 2 && CombatPowerScore.GradeOf(23000, true) == 3 &&
            CombatPowerScore.GradeOf(52000, true) == 4 && CombatPowerScore.GradeOf(65000, true) == 5 &&
            CombatPowerScore.GradeOf(130000, true) == 6 && CombatPowerScore.GradeOf(999999, true) == 6 &&
            CombatPowerScore.GradeOf(1000000, true) == 7 && CombatPowerScore.GradeOf(1799999, true) == 7 &&
            CombatPowerScore.GradeOf(1800000, true) == 8 && CombatPowerScore.GradeOf(2699999, true) == 8 &&
            CombatPowerScore.GradeOf(2700000, true) == 9, "新版十段门槛边界");
        int[] gradeStarts = [0, 3100, 8100, 23000, 52000, 65000, 130000, 1000000, 1800000, 2700000];
        for (int grade = 0; grade < gradeStarts.Length; grade++)
            That(CombatPowerScore.GradeOf(gradeStarts[grade], true) == grade &&
                (grade == 0 || CombatPowerScore.GradeOf(gradeStarts[grade] - 1, true) == grade - 1),
                $"新段位{CombatPowerScore.GradeNames[grade]}到线晋级、差一分保留前档");
        That(CombatPowerScore.GradeOf(3598761, true) == 9 && CombatPowerScore.GradeOf(4917423, true) == 9 &&
            CombatPowerScore.GradeOf(6452090, true) == 9, "卷卷、大怪和吴哥毕业样本按最终270万门槛进入斗皇");
        That(CombatPowerScore.ExpectedAttack(0, 0x23, 1200, 1300, 800, 500, 250, 0, 50) == 2400 &&
            CombatPowerScore.ExpectedAttack(5, 0x24, 1200, 3000, 800, 500, 250, 0, 50) == 2000 &&
            CombatPowerScore.ExpectedAttack(5, 0x23, 1200, 3000, 800, 500, 250, 0, 50) == 3750 &&
            CombatPowerScore.ExpectedAttack(3, 0x22, 1200, 3000, 800, 500, 250, 0, 50) == 3750,
            "按 CHR 首转编号区分物理固伤、魔法固伤和一般分支");
        string Body(byte[] body)
        {
            int t = BinaryPrimitives.ReadInt32LittleEndian(body);
            return Encoding.ASCII.GetString(body, 8 + t, BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4 + t)));
        }
        That(Body(MachineCharacterScorePackets.BuildCombat(Nonce, 42, 7, "partial", 72697, 8764, 6900, 4000, 15405, 3800, 5, 10000)) ==
            "2|0123456789abcdef0123456789abcdef|42|7|cp-official|v1|partial|72697|8764|6900|4000|15405|3800|5|10000", "双端黄金正文v2");
        string markedNonce = MachineCharacterScorePackets.CombatDetailsNoncePrefix + Nonce[8..];
        That(Body(MachineCharacterScorePackets.BuildCombat(markedNonce, 42, 7, "complete", 72697, 8764,
            6900, 4000, 15405, 3800, 5, 10000, new(3000, 1000, 14000, 1405, 2000, 1500), "黑暗君主", 95)) ==
            $"2d|{markedNonce}|42|7|cp-official|v1|complete|72697|8764|6900|3000|14000|2000|5|10000|1000|1405|1500|D19E97661B543B4E|95",
            "独立乘区和职业等级精确回包");
        string max = Body(MachineCharacterScorePackets.BuildCombat(Nonce, ushort.MaxValue, long.MaxValue, "complete", int.MaxValue,
            int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, 9, 10000));
        That(max.Split('|').Length == 15 && max.Length <= 600, "v2最大字段在600字节内");
        void Reject(Action action) { bool ok = false; try { action(); } catch (InvalidDataException) { ok = true; } That(ok, "v2无效字段拒绝"); }
        Reject(() => MachineCharacterScorePackets.BuildCombat("bad", 1, 0, "complete", 0, 0, 0, 0, 0, 0, 0, 1));
        Reject(() => MachineCharacterScorePackets.BuildCombat(Nonce, 1, 0, "unrated", 0, 0, 0, 0, 0, 0, 0, 1));
        Reject(() => MachineCharacterScorePackets.BuildCombat(Nonce, 1, 0, "complete", -1, 0, 0, 0, 0, 0, 0, 1));
        Reject(() => MachineCharacterScorePackets.BuildCombat(Nonce, 1, 0, "complete", 0, 0, 0, 0, 0, 0, 10, 1));
        Reject(() => MachineCharacterScorePackets.BuildCombat(Nonce, 1, 0, "complete", 0, 0, 0, 0, 0, 0, 0, 0));
        That(SelfCharacterScoreProjection.MachineVersion(new(3, 0, 0, 0, "#cp-score/2 " + Nonce)) == 2 &&
            SelfCharacterScoreProjection.MachineNonce(new(3, 0, 0, 0, "#cp-score/2 " + Nonce)) == Nonce &&
            SelfCharacterScoreProjection.MachineVersion(new(3, 0, 0, 0, "#cp-score/1 " + Nonce)) == 1, "v2命令同nonce合同");
        That(!SelfCharacterScoreProjection.MachineNamespace(new(3, 0, 0, 0, "#cp-score/2x")) &&
            SelfCharacterScoreProjection.MachineNamespace(new(3, 0, 0, 0, "#cp-score/2 bad")) &&
            SelfCharacterScoreProjection.MachineNonce(new(3, 0, 0, 0, "#cp-score/2 bad")) is null, "v2坏语法拒绝，相似消息不劫持");
        Console.WriteLine($"CombatPowerTests: {Count - before} passed");
    }

    static void CheckHighestElementWhite(CharacterInvestmentSnapshot snapshot, Dictionary<int, ItemTemplate> current)
    {
        var strings = new List<string>();
        string Resolve(int index) => strings[index];
        PvfToken Text(string text, byte type = 6) { strings.Add(text); return new(type, strings.Count - 1); }
        PvfToken Tag(string name) => Text("[" + name + "]", 3);
        PvfToken N(int value) => new(0, value);
        PvfToken[] Selector(string element, int group = 0, int value = 35, string comparison = "maximum",
            string? outputElement = null, int lifetime = 5000, bool appendage = false)
        {
            List<PvfToken> tokens = [Tag("if"), Tag("time"), N(500), N(1), N(0), Tag("compare stat"),
                Tag("compare target stat"), Text(element + " attack"), Text(comparison), Tag("/compare stat"), Tag("/if"),
                Tag("then"), Tag("target"), Text("myself"), N(-1), Tag("equipment duration"), N(lifetime),
                Tag("add absolute damage buff"), N(group), Text(outputElement ?? element), Text("%"), N(value)];
            if (appendage) tokens.AddRange([Tag("appendage control"), Text("add condition add absolute damage"),
                Text("string"), N(3), Text("-1"), Text("my appendage"), Text("338")]);
            tokens.Add(Tag("/then"));
            return [.. tokens];
        }
        ImmutableArray<CombatEffectRow> ReadRows(IEnumerable<PvfToken> tokens, bool tier = false)
        {
            PvfToken[] content = tier ? [Tag("piece set ability"), N(3), .. tokens, Tag("/piece set ability")] : [.. tokens];
            var document = new PvfTokenDocument(content, Resolve);
            var registry = new PvfTokenDocument([Tag("equipment part set"), N(12594), Text("test.equ"), Text("测试套装"),
                Text("测试项链"), Text("[amulet]"), N(0), N(0), Tag("/equipment part set")], Resolve);
            var catalog = new CharacterInvestmentMetadataCatalog(path => path == "etc/equipmentpartset.etc" ? registry : document,
                Resolve, new Dictionary<int, string> { [1] = "test.equ" }, new Dictionary<int, string>());
            return tier ? catalog.ReadCombatSetTiers(12594).Single().Rows : catalog.ReadCombatEffects(1);
        }
        var fixedAliases = ReadRows([Tag("add physical attack"), N(50), Tag("add magical attack"), N(60),
            Tag("add equipment physical attack"), N(67), N(67), Tag("add equipment magical attack"), N(68), N(68),
            Tag("add separate attack"), N(69), N(69), Tag("add physical critical hit"), N(3),
            Tag("add magical critical hit"), N(3)]);
        That(fixedAliases.Select(row => (row.Stat, row.Value)).SequenceEqual(new (string, double)[]
            { ("physical attack", 50), ("magical attack", 60), ("equipment physical attack", 67),
                ("equipment magical attack", 68), ("separate attack", 69), ("physical critical hit", 3),
                ("magical critical hit", 3) }) && fixedAliases.All(row => row.RevisedOnly),
            "原生附魔固定面板别名正确归一，双值向量只贡献一份且不改变旧兼容评分");
        string[] elements = ["fire", "water", "light", "dark"];
        var selectors = elements.SelectMany(element => Selector(element)).ToArray();
        var directRows = ReadRows(selectors);
        var setRows = ReadRows(selectors, true);
        That(directRows.Length == 4 && directRows.All(row => row.Standing && row.HighestElementWhiteGroup == 0) &&
            setRows.SequenceEqual(directRows), "装备与套装的最高属强周期白字解析成同一组四路互斥来源");
        var templates = new Dictionary<int, ItemTemplate>(current);
        for (int i = 0; i < 3; ++i)
            templates[1000 + i] = current[2] with { Id = 1000 + i, EquipmentSlot = (byte)(19 + i) };
        var baseRows = new CombatEffectRow[] { new("separate attack", "+", "", 1000),
            new("add absolute damage buff", "%", "all", 10) };
        CombatPowerResult Run(ImmutableArray<CombatEffectRow> selected, string best, string source = "item",
            ImmutableArray<CombatEffectRow> later = default)
        {
            int[] cards = [490017007, 490017008, 490017009];
            var jewelry = Enumerable.Range(0, 3).Select(i => new InventoryItem(100 + i,
                new(InventoryListType.Equipment, (short)(19 + i)), new(1000 + i, ItemKind.Equipment, 1)
                { EnchantCardId = source == "bead" ? cards[i] : 0 }));
            var test = snapshot with { Worn = source == "item" ? snapshot.Worn : [.. snapshot.Worn, .. jewelry] };
            return CombatPowerScore.Calculate(test, Level(1000, 0), id => templates[id],
                id => id == 1 ? [.. baseRows, new(best + " attack", "+", "", 220), .. source == "item" ? selected : []]
                    : id == 2 && !later.IsDefault ? later : [], (_, _) => [],
                id => source == "set" && id is >= 1000 and <= 1002 ? 12594 : null,
                _ => [new(3, selected)], new(_ => null, _ => null, () => []));
        }
        foreach (string best in elements)
        {
            var item = Run(directRows, best);
            var set = Run(setRows, best, "set");
            var bead = Run(setRows, best, "bead");
            That(item.Rework?.ElementalWhiteBp == 7000 && item.WhiteBp == 8000 &&
                set.Rework?.ElementalWhiteBp == 7000 && set.WhiteBp == 8000 &&
                bead.Rework?.ElementalWhiteBp == 7000 && bead.WhiteBp == 8000,
                "四属性最高分支只取一条35%，与10%普通白字独立；装备/真套/宝珠套一致：" + best);
        }
        var laterElement = Run(directRows, "fire", later: [new("water attack", "+", "", 440)]);
        That(laterElement.Rework?.ElementalWhiteBp == 10500,
            "属强全部来源汇总后才选分支，后遍历装备改变最高属强时不能沿用前值");
        var tied = ReadRows(Selector("fire", value: 35).Concat(Selector("water", value: 40)));
        var fireTie = Run(tied, "fire", later: [new("water attack", "+", "", 220)]);
        var waterFirst = ReadRows(Selector("water", value: 40).Concat(Selector("fire", value: 35)));
        That(fireTie.Rework?.ElementalWhiteBp == 7000 &&
            Run(waterFirst, "fire", later: [new("water attack", "+", "", 220)]).Rework?.ElementalWhiteBp == 8000,
            "同组相同属强按PVF声明顺序保留第一路，不相加也不按白字数值选错路");
        var missingWinner = ReadRows(Selector("fire"));
        That(Run(missingWinner, "water").Rework?.ElementalWhiteBp == 0,
            "来源缺少最高属性对应分支时不把较低属性伪作最高");
        var twoGroups = ReadRows(selectors.Concat(elements.SelectMany(element => Selector(element, 1, 5))));
        That(Run(twoGroups, "dark").Rework?.ElementalWhiteBp == 8000,
            "不同原生白字选择器独立保留，不把不同组错误去重");
        foreach (var rejected in new[]
        {
            Selector("fire", comparison: "minimum"), Selector("fire", outputElement: "water"),
            Selector("fire", lifetime: 100), Selector("fire", appendage: true)
        })
        {
            var rows = ReadRows(rejected);
            That(rows.All(row => row.HighestElementWhiteGroup is null && !row.Standing) &&
                Run(rows, "fire").Rework?.ElementalWhiteBp > 0,
                "最低比较、元素不匹配、无法续期或APD触发不伪作常驻，但静态评分仍提前计入其属白");
        }
    }

    static void CheckStaticConditionDamage(CharacterInvestmentSnapshot snapshot, Dictionary<int, ItemTemplate> templates)
    {
        CombatEffectRow Conditional(string stat, double value, string element = "") => new(stat, "%", element, value, true);
        CombatPowerResult Run(params CombatEffectRow[] rows) => CombatPowerScore.Calculate(snapshot, Level(1000, 0),
            id => templates[id], id => id == 1 ? [new("equipment physical attack", "+", "", 1000),
                new("fire attack", "+", "", 220), .. rows] : [], (_, _) => [], _ => null, _ => [],
            new(_ => null, _ => null, () => []));
        var result = Run(Conditional("unique increase damage", 20), Conditional("unique increase damage", 30),
            Conditional("add increase damage", 10),
            Conditional("unique increase critical damage", 40), Conditional("add increase critical damage", 15),
            Conditional("all attack bonus rate", 25), Conditional("skill attack bonus rate", 20),
            Conditional("add absolute damage buff", 10, "all"), Conditional("add absolute damage buff", 20, "all"),
            new("add absolute damage buff", "%", "all", 5),
            Conditional("add absolute damage buff", 10, "fire") with { WhiteSelector = 1 },
            Conditional("add absolute damage buff", 10, "water") with { WhiteSelector = 1 });
        That(!result.Partial && result.YellowBp == 4000 && result.CritDamageBp == 5500 && result.WhiteBp == 4500 &&
            result.Breakdown.SkillAttackBp == 2000 && result.Rework is { FinalDamageBp: 2500, ElementalWhiteBp: 2000 },
            "静态提前计条件黄爆、追黄追爆、最终、技攻和普通/属白；同组白字取最高，独立组累加");
        var plain = Run();
        That(Run(Conditional("equipment physical attack", 20), Conditional("physical attack", 10)).BaseScore > plain.BaseScore,
            "条件百分比三攻与力智提前纳入基础分，无需副本或触发状态");
        var triggeredPanel = Run(new("physical attack", "+", "", 100, true),
            new("equipment physical attack", "+", "", 200, true), new("separate attack", "+", "", 300, true),
            new("physical critical hit", "+", "", 10, true), new("all elemental attack", "+", "", 20, true),
            new("fire attack", "+", "", 50, true));
        That(triggeredPanel.Rework is { Strength: 200, Physical: 2160, Independent: 300, Element: 290,
                PhysicalCritBp: 1300 },
            "副本条件触发的固定力智三攻、暴击、全属强和单属强均提前计入静态面板");
        That(Run(Conditional("all attack bonus rate", 50) with { MinimumUpgrade = 30, MaximumUpgrade = 30 }).Total == plain.Total &&
            Run(Conditional("skill attack bonus rate", 99) with { ExcludedFromRework = true }).Total == plain.Total,
            "实际强化门槛及决斗场排除仍有效，不把所有条件无差别放行");
        var combined = Run(Conditional("skill attack bonus rate", 10), Conditional("skill attack bonus rate", 20));
        That(combined.Breakdown.SkillAttackBp == 2000 &&
            Run(new("skill attack bonus rate", "%", "", 10), Conditional("skill attack bonus rate", 20)).Breakdown.SkillAttackBp == 3200,
            "同源条件阶梯取最高20%，独立常驻10%与条件20%按1.1乘1.2");
        var tianyu = Run(Conditional("add absolute damage buff", 45, "all") with { WhiteSelector = -1 },
            Conditional("add absolute damage buff", 25, "fire") with { WhiteSelector = -1 },
            Conditional("add absolute damage buff", 25, "water") with { WhiteSelector = -1 },
            new("fire attack", "+", "", 50, true));
        That(tianyu.Rework is { Element: 270, ElementalWhiteBp: 5568 } && tianyu.WhiteBp == 5568,
            "天御按真实25%属白和触发50属强计算，不叠45%普通白字，不以30%替换真实数值");
        var lowElement = Run(Conditional("add absolute damage buff", 80, "all") with { WhiteSelector = -1 },
            Conditional("add absolute damage buff", 25, "fire") with { WhiteSelector = -1 });
        That(lowElement.WhiteBp == 8000 && lowElement.Rework?.ElementalWhiteBp == 0,
            "同选择器的普通白字和属白按可达有效值选一个，不能固定偏向属白");

        int[] cards = [490017007, 490017008, 490017009];
        int[] donors = [100300733, 100312425, 100322294];
        var jewelry = Enumerable.Range(0, 3).Select(index => templates[2] with
            { Id = 101 + index, EquipmentSlot = (byte)(19 + index) }).ToDictionary(item => item.Id);
        CombatPowerResult Beads(int beadCount, bool nativeSet = false)
        {
            var worn = Enumerable.Range(0, 3).Select(index => new InventoryItem(300 + index,
                new(InventoryListType.Equipment, (short)(19 + index)), new(101 + index, ItemKind.Equipment, 1)
                    { EnchantCardId = index < beadCount ? cards[index] : 0 }));
            return CombatPowerScore.Calculate(snapshot with { Worn = [.. snapshot.Worn, .. worn] }, Level(1000, 0),
                id => jewelry.GetValueOrDefault(id) ?? templates[id],
                id => id == 1 ? [new("equipment physical attack", "+", "", 1000)] : donors.Contains(id)
                    ? [Conditional("skill attack bonus rate", 20), new("physical attack", "+", "", 999),
                        new("light attack", "+", "", 24), new("physical critical hit", "+", "", 3)] : [],
                (card, _) => cards.Contains(card) ? [new("skill attack bonus rate", "%", "", 20),
                    new("physical attack", "+", "", 125), new("light attack", "+", "", 24),
                    new("physical critical hit", "+", "", 3), new("magical critical hit", "+", "", 3)] : [],
                id => nativeSet && jewelry.ContainsKey(id) ? 12594 : null,
                id => id == 12594 ? [new(2, [new("physical attack", "+", "", 100, true),
                    Conditional("unique increase damage", 20)]), new(3, [new("fire attack", "+", "", 50, true),
                    Conditional("add absolute damage buff", 15, "all")])] : [],
                new(_ => null, _ => null, () => []));
        }
        var complete = Beads(3);
        var incomplete = Beads(2);
        var nativeComplete = Beads(3, true);
        That(!complete.Partial && complete.Rework is { Strength: 575, Element: 72, PhysicalCritBp: 1200,
                MagicalCritBp: 1200 } &&
            complete.YellowBp == 2000 && complete.WhiteBp == 1500 && complete.Breakdown.SkillAttackBp == 7280,
            "原生附魔125力智、24光强及双暴击只进面板一次，套装50火强与72光强分开比较，不混入来源999基础力量");
        That(incomplete.Rework is { Strength: 350, Element: 48 } && incomplete.YellowBp == 0 && incomplete.WhiteBp == 0,
            "拆掉一颗只移除该珠常驻面板和套装增益，其余两颗真实附魔面板保留");
        That(nativeComplete.Total == complete.Total && nativeComplete.YellowBp == complete.YellowBp &&
            nativeComplete.WhiteBp == complete.WhiteBp && nativeComplete.Rework == complete.Rework,
            "身上真套与对应宝珠套同时存在时只计一次套装，不重复叠加面板和黄白");
    }

    static CombatPowerResult CheckReworked(CharacterInvestmentSnapshot snapshot, Dictionary<int, ItemTemplate> current)
    {
        var templates = new Dictionary<int, ItemTemplate>(current)
        {
            [3] = current[1] with { Id = 3, Kind = ItemKind.Avatar, EquipmentSlot = 10, MinimumLevel = 0, Grade = 10, Rarity = 2 },
            [4] = current[1] with { Id = 4, Kind = ItemKind.Talisman, EquipmentSlot = 34, MinimumLevel = 95, Rarity = 4, Grade = 30 },
            [5] = current[1] with { Id = 5, Kind = ItemKind.Rune, EquipmentSlot = 0 },
            [6] = current[1] with { Id = 6, Kind = ItemKind.Creature, EquipmentSlot = 26 }
        };
        InventoryItem Worn(int id, ItemKind kind, short slot, int expiry = 0) =>
            new(100 + id + slot, new(kind == ItemKind.Rune ? InventoryListType.Talisman : InventoryListType.Equipment, slot),
                new(id, kind, 1) { ExpireTime = expiry });
        var stone = Worn(4, ItemKind.Talisman, 34);
        stone = stone with { Core = new TalismanSocketColors(1, 2, 3).Apply(stone.Core) };
        var test = snapshot with { Worn = [.. snapshot.Worn, Worn(3, ItemKind.Avatar, 10), stone,
            Worn(5, ItemKind.Rune, 210), Worn(6, ItemKind.Creature, 26), Worn(6, ItemKind.Creature, 33),
            Worn(6, ItemKind.Creature, 26, checked((int)snapshot.Equipment.ObservedAt))] };
        var result = CombatPowerScore.Calculate(test, Level(1000, 0), id => templates[id], id => id switch
        {
            1 => [new("equipment physical attack", "+", "", 1000), new("equipment magical attack", "+", "", 100),
                new("equipment physical attack", "%", "", 20), new("physical attack", "%", "", 10),
                new("physical critical hit", "+", "", 50), new("fire attack", "+", "", 220),
                new("unique increase damage", "%", "", 30), new("add increase damage", "%", "", 10),
                new("unique increase critical damage", "%", "", 20), new("add increase critical damage", "%", "", 5),
                new("add absolute damage buff", "%", "fire", 10), new("all attack bonus rate", "%", "", 5, true)
                { MinimumUpgrade = 31, MaximumUpgrade = 31 }, new("all attack bonus rate", "%", "", 50, true)
                { MinimumUpgrade = 30, MaximumUpgrade = 30 }],
            2 => [new("unique increase damage", "%", "", 32), new("add increase damage", "%", "", 7),
                new("unique increase critical damage", "%", "", 15), new("add increase critical damage", "%", "", 4),
                new("skill attack bonus rate", "%", "", 20)],
            3 => [new("skill attack bonus rate", "%", "", 3, true) { Standing = true },
                new("skill attack bonus rate", "%", "", 99, true) { ExcludedFromRework = true }],
            6 => [new("add absolute damage buff", "%", "all", 15)],
            _ => []
        }, (_, _) => [], _ => null, _ => [], new(id => id == 4 ? new(templates[4], [0], 25) : null,
            id => id == 5 ? new(templates[5], [0], 25, RuneCamp.Terracotta, 3) : null,
            () => [new("physical attack", "+", "", 20)]));
        That(!result.Partial && result.Rework is { EquipmentPoints: 4650, AvatarPoints: 250,
                TalismanPoints: 2450, RunePoints: 600, Physical: 1834, Strength: 132 },
            $"新版装备、装扮、护石、符文与匹配的有效攻击独立计入。{result.Rework}，{string.Join(", ", result.Notes)}");
        // 仿官方拟合：基础1833.6×1.265×(1+220/300)×0.15386=618.590068096。
        // 装备4650进入乘区，护石2450和符文600直接加；总分为20792.38201395。
        That(result.BaseScore == 619 && result.Total == 20792 && result.WhiteBp == 3500 &&
            result.YellowBp == 4900 && result.CritDamageBp == 2900 &&
            result.Breakdown == new CombatPowerBreakdown(3200, 1700, 2000, 900, 75171, 2360) &&
            result.Rework is { ElementalWhiteBp: 2000, FinalDamageBp: 500 },
            $"拟合基础、装备进入伤害乘区、护石和符文直接积分均对应固定算例。{result}");
        return result;
    }

    // 真实PVF普查：全部装备脚本可读率与主要伤害词条覆盖，证明标签映射对当前资源有效。
    public static void RunResource(ItemResources resources)
    {
        int before = Count;
        var metadata = resources.CharacterInvestmentMetadata;
        bool Standing(int id, string stat, double value, int upgrade = 0) => metadata.ReadCombatEffects(id)
            .Any(row => row.Stat == stat && row.Value == value && row.AppliesToStandingScore(upgrade));
        That(Standing(101040549, "skill attack bonus rate", 55) && Standing(101040549, "all attack bonus rate", 32) &&
             Standing(100070630, "add increase damage", 20) && Standing(100170597, "physical critical hit", 12),
            "真实夜语黑瞳和超界装备的常驻触发与暴击别名");
        That(Standing(401580312, "skill attack bonus rate", 3) && Standing(401500535, "skill attack bonus rate", 3) &&
            Standing(400990447, "add absolute damage buff", 15) && Standing(400330267, "add increase critical damage", 18) &&
            !Standing(400330267, "add increase critical damage", 9), "真实克隆装扮与宠物的通用词条，排除称号决斗场分支");
        That(Standing(100300733, "all attack bonus rate", 1, 1) && Standing(100300733, "all attack bonus rate", 12, 16) &&
            !Standing(100300733, "all attack bonus rate", 11, 16), "真实恍惚强化增幅梯度按已穿实例生效");
        if (resources.EpicCollection is not null && resources.EpicCollectionNativeBox is null)
            That(metadata.ReadCombatCollectBox(201).Any(row => row.Stat == "physical attack" && row.Value == 2) &&
                metadata.ReadCombatCollectBox(202).Any(row => row.Stat == "separate attack" && row.Value == 3) &&
                metadata.ReadCombatCollectBox(203).Any(row => row.Stat == "equipment physical attack" && row.Value == 1),
                "三个史诗收集箱按当前原生奖励表读取");
        That(EpicBeadCombatSources.ByCard.Count == 133 && EpicBeadCombatSources.RequiredPieces.Count == 19,
            "史诗宝珠登记覆盖 133 颗和 19 套");
        foreach (var (cardId, source) in EpicBeadCombatSources.ByCard)
        {
            That(resources.Items.Get(source.EquipmentId).EquipmentSlot == source.Slot,
                $"宝珠 {cardId} 的源装备与穿戴槽取自当前资源");
            _ = metadata.ReadCombatEnchant(cardId, 0);
            _ = metadata.ReadCombatEffects(source.EquipmentId);
        }
        foreach (int setId in EpicBeadCombatSources.RequiredPieces.Keys)
            _ = metadata.ReadCombatSetTiers(setId);
        var watch = Stopwatch.StartNew();
        int total = 0, failed = 0, setFailed = 0, sets = 0;
        var stats = new Dictionary<string, int>(StringComparer.Ordinal);
        var failures = new Dictionary<string, int>(StringComparer.Ordinal);
        var setIds = new HashSet<int>();
        foreach (int id in metadata.CombatEquipmentIds.OrderBy(i => i))
        {
            total++;
            try
            {
                foreach (var row in metadata.ReadCombatEffects(id).DistinctBy(r => r.Stat))
                    stats[row.Stat] = stats.GetValueOrDefault(row.Stat) + 1;
                if (metadata.ReadCombatSetId(id) is { } set) setIds.Add(set);
            }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException)
            { failed++; failures[error.Message] = failures.GetValueOrDefault(error.Message) + 1; }
        }
        foreach (int set in setIds)
        {
            try { if (metadata.ReadCombatSetTiers(set).Length > 0) sets++; }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException)
            { setFailed++; failures[error.Message] = failures.GetValueOrDefault(error.Message) + 1; }
        }
        Console.WriteLine($"CombatPowerTests.Resource: equipment={total} failed={failed} sets={setIds.Count} tiered={sets} setFailed={setFailed} " +
            string.Join(' ', stats.OrderBy(p => p.Key).Select(p => $"[{p.Key}]={p.Value}")) + $" elapsed={watch.ElapsedMilliseconds}ms");
        foreach (var failure in failures.OrderByDescending(p => p.Value))
            Console.WriteLine($"CombatPowerTests.Resource.Partial: count={failure.Value} reason={failure.Key}");
        That(total > 1000 && failed * 50 < total, "真实装备脚本可读率>98%");
        foreach (string stat in new[] { "unique increase damage", "unique increase critical damage", "add absolute damage buff",
            "equipment physical attack", "physical attack", "add increase damage" })
            That(stats.GetValueOrDefault(stat) > 0, "真实PVF存在词条：" + stat);
        That(sets > 0 && setFailed * 10 <= setIds.Count, "真实套装阶梯可读");
        Console.WriteLine($"CombatPowerTests.Resource: {Count - before} passed");
    }
}

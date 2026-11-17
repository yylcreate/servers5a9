using DfoServer.Game.Events;

namespace DfoServer.Network.Builders;

internal static class ActivityCalendarPages
{
    public static IReadOnlyList<EventInfoDesignPage> Create(IReadOnlyCollection<ushort> enabled)
    {
        var pages = new List<EventInfoDesignPage>();
        foreach (ushort id in enabled.Distinct().Order())
        {
            var definition = ServerEventDefinition.Find(id);
            string title = id == 2484 ? "DNF礼遇特权" : definition?.Name ?? throw new InvalidDataException("未登记的日历活动");
            var (route, description) = id switch
            {
                2370 => ("95jp daily attendance/0/0", "每日通关两次推荐地下城，领取每日和累计签到奖励。"),
                2208 => ("95jp weekly attendance/0/0", "通关推荐地下城完成周签到，可补签并领取累计奖励。"),
                228 => ("pcbang benefit play time window/0/0", "累计在线时间，领取每日和累计奖励。"),
                2520 => ("95jp battle pass/0/0", "完成探险任务获得经验，按当前赛季领取等级奖励。"),
                2532 => ("monster mock battle event/0/0", "通过诺兰参加阿拉德谋略战，培养怪物并挑战关卡。"),
                2378 => ("red envelope event/0/0", "通过公会红包入口购买、发放和领取红包。"),
                2484 => ("95jp privilege service/0/0", "查看礼遇资格、每日奖励与累计登录奖励。"),
                64 => ("design popup window/2/0", "通关后购买黄金卡牌，可获得双份物品奖励。"),
                266 => ("design popup window/2/0", "打开商城的积分商城页，按商品价格兑换奖励。"),
                312 => ("agit war spec event/0/0", "完成五档强者之路任务，领取简单、英雄及匹配奖励礼盒。"),
                2037 => ("design popup window/2/0", "开启赛丽亚幸运盒累计幸运值，达到阶段可获得双倍奖励。"),
                2395 => ("design popup window/2/0", "前往魔界营地的红尾乔纳森，使用时空石商店。"),
                2514 => ("design popup window/2/0", "50级并完成前置任务后，在赛丽亚旅馆寻找神秘猫咪与巴斯泰托。"),
                2522 => ("design popup window/2/0", "在黑市寻找奇怪的增幅器，兑换权能碎片材料并进行专用增幅，最高+31。"),
                10005 => ("design popup window/2/0", "前往星河裂缝活动NPC，按活动资格进入地下城。"),
                _ => throw new InvalidDataException("该活动已有独立日历页面或尚无日历声明")
            };
            string content = "[text_control] 2 ``` " + title + " ``` 12 36 `COLOR_WHITE` ``` " +
                description + " ``` 12 76 `COLOR_WHITE`\n";
            pages.Add(new(id, 1, "", "", 2, 4, title, title, "", 0, 0, route, content, true));
        }
        return pages;
    }
}

using Schedule.Core.Models;
using Schedule.Core.Scheduling;

namespace Schedule.Core.Tests.Cases;

/// <summary>v0.9.1 修复的回归用例：改期整个系列、跨窗口改期、本次已完成仍提醒、周末起始的工作日重复。</summary>
public static class RegressionTests
{
    public static void Run()
    {
        TestRunner.Section("回归修复");

        RescheduleWholeSeriesFromLaterOccurrence();
        RescheduleWholeSeriesFromMovedOccurrence();
        MovedOutOfWindow();
        DoneOccurrenceIsNotReminded();
        WeekdaysStartingOnWeekend();
    }

    private static ScheduleItem WeeklySeries() => new()
    {
        Title = "每周例会",
        Start = new DateTime(2025, 6, 2, 10, 0, 0), // 周一
        End = new DateTime(2025, 6, 2, 11, 0, 0),
        Repeat = RepeatKind.Weekly,
        ReminderOffsets = new List<int> { 30 },
    };

    /// <summary>拖动第 3 周那一次、按住 Shift 平移整个系列：只应平移 1 天，而不是 15 天。</summary>
    private static void RescheduleWholeSeriesFromLaterOccurrence()
    {
        var series = WeeklySeries();
        series.UpsertOverride(new OccurrenceOverride
        {
            OriginalStart = new DateTime(2025, 6, 9, 10, 0, 0),
            Title = "例会（线上）",
        });

        series.RescheduleSeries(
            new DateTime(2025, 6, 16, 10, 0, 0),
            new DateTime(2025, 6, 17, 10, 0, 0),
            new DateTime(2025, 6, 17, 11, 0, 0));

        TestRunner.Equal(new DateTime(2025, 6, 3, 10, 0, 0), series.Start, "整体改期按被拖动那一次算偏移：首次变成 6/3");
        TestRunner.Equal(new DateTime(2025, 6, 3, 11, 0, 0), series.End, "结束时间跟着平移，时长不变");
        TestRunner.Equal(new DateTime(2025, 6, 10, 10, 0, 0), series.OccurrenceOverrides[0].OriginalStart, "已有的本次例外键同样平移 1 天");

        var june = OccurrenceCalculator.ExpandWithOverrides(series, new DateTime(2025, 6, 1), new DateTime(2025, 6, 30, 23, 59, 0));
        TestRunner.Equal(4, june.Count, "6 月共 4 次（6/3 起每周二：6/3 6/10 6/17 6/24）");
        TestRunner.Check(june.All(o => o.Start.DayOfWeek == DayOfWeek.Tuesday), "全部落在周二");
        TestRunner.Check(june.Any(o => o.Start == new DateTime(2025, 6, 17, 10, 0, 0)), "被拖动的那一次落在目标时间");
        TestRunner.Equal("例会（线上）", june.First(o => o.IsOverride).Item.Title, "例外内容仍挂在对应的那一次上");

        // 改时长：给出新的结束时间时系列时长随之改变
        var resized = WeeklySeries();
        resized.RescheduleSeries(new DateTime(2025, 6, 9, 10, 0, 0), new DateTime(2025, 6, 9, 9, 0, 0), new DateTime(2025, 6, 9, 11, 0, 0));
        TestRunner.Equal(new DateTime(2025, 6, 2, 9, 0, 0), resized.Start, "提前 1 小时");
        TestRunner.Equal(TimeSpan.FromHours(2), resized.Duration, "时长改成 2 小时");

        // 不给结束时间：沿用原时长
        var keep = WeeklySeries();
        keep.RescheduleSeries(new DateTime(2025, 6, 9, 10, 0, 0), new DateTime(2025, 6, 9, 14, 0, 0), null);
        TestRunner.Equal(new DateTime(2025, 6, 2, 14, 0, 0), keep.Start, "未给结束时间：只平移");
        TestRunner.Equal(TimeSpan.FromHours(1), keep.Duration, "未给结束时间：时长保持 1 小时");

        // 非重复日程（发生时间就是它的开始时间）照旧
        var single = new ScheduleItem { Title = "单次", Start = new DateTime(2025, 6, 4, 9, 0, 0), End = new DateTime(2025, 6, 4, 9, 30, 0) };
        single.RescheduleSeries(single.Start, new DateTime(2025, 6, 5, 9, 0, 0), new DateTime(2025, 6, 5, 9, 30, 0));
        TestRunner.Equal(new DateTime(2025, 6, 5, 9, 0, 0), single.Start, "非重复日程整体改期");
        TestRunner.Equal(new DateTime(2025, 6, 5, 9, 30, 0), single.End, "非重复日程结束时间同步");
    }

    /// <summary>那一次已经单独改过期，再按住 Shift 拖它：偏移量要按它当前显示的时间算。</summary>
    private static void RescheduleWholeSeriesFromMovedOccurrence()
    {
        var series = WeeklySeries();
        var original = new DateTime(2025, 6, 23, 10, 0, 0);
        series.UpsertOverride(new OccurrenceOverride
        {
            OriginalStart = original,
            NewStart = new DateTime(2025, 6, 24, 14, 0, 0),
            NewEnd = new DateTime(2025, 6, 24, 15, 0, 0),
        });

        // 用户看到的是 6/24 14:00，把它往后拖 1 小时
        series.RescheduleSeries(original, new DateTime(2025, 6, 24, 15, 0, 0), new DateTime(2025, 6, 24, 16, 0, 0));

        TestRunner.Equal(new DateTime(2025, 6, 2, 11, 0, 0), series.Start, "按改期后的显示时间算偏移：系列只平移 1 小时");
        TestRunner.Equal(new DateTime(2025, 6, 24, 15, 0, 0), series.OccurrenceOverrides[0].NewStart!.Value, "那一次自己的改期时间也平移 1 小时");
    }

    /// <summary>原始时间在窗口内、被改期到窗口外的那一次，不能出现在这个窗口的结果里。</summary>
    private static void MovedOutOfWindow()
    {
        var series = WeeklySeries();
        series.UpsertOverride(new OccurrenceOverride
        {
            OriginalStart = new DateTime(2025, 6, 9, 10, 0, 0),
            NewStart = new DateTime(2025, 6, 18, 15, 0, 0),
        });

        var originalWeek = OccurrenceCalculator.ExpandWithOverrides(series, new DateTime(2025, 6, 8), new DateTime(2025, 6, 14, 23, 59, 0));
        TestRunner.Equal(0, originalWeek.Count, "改期到下周的那一次不再出现在原来那一周");

        var targetWeek = OccurrenceCalculator.ExpandWithOverrides(series, new DateTime(2025, 6, 15), new DateTime(2025, 6, 21, 23, 59, 0));
        TestRunner.Equal(2, targetWeek.Count, "目标那一周有 6/16 与改过来的 6/18 两次");
        TestRunner.Check(targetWeek.All(o => o.Start >= new DateTime(2025, 6, 15) && o.Start <= new DateTime(2025, 6, 21, 23, 59, 0)),
            "结果的开始时间全部落在窗口内");

        // 月视图：改到当月之外就不该占着原来的格子
        var cells = CalendarLayout.BuildMonth(new[] { series }, 2025, 6, new DateTime(2025, 6, 1));
        TestRunner.Equal(0, cells.First(c => c.Date == new DateOnly(2025, 6, 9)).Events.Count, "月视图原日期格为空");
        TestRunner.Equal(1, cells.First(c => c.Date == new DateOnly(2025, 6, 18)).Events.Count, "月视图新日期格有一条");
    }

    /// <summary>「仅本次」标成已完成 / 已取消的那一次，到点不应再提醒。</summary>
    private static void DoneOccurrenceIsNotReminded()
    {
        var series = WeeklySeries();
        series.UpsertOverride(new OccurrenceOverride
        {
            OriginalStart = new DateTime(2025, 6, 9, 10, 0, 0),
            Status = ItemStatus.Done,
        });
        series.UpsertOverride(new OccurrenceOverride
        {
            OriginalStart = new DateTime(2025, 6, 16, 10, 0, 0),
            Status = ItemStatus.Canceled,
        });

        var doneDue = ReminderPlanner.CollectDue(new[] { series }, new DateTime(2025, 6, 9, 9, 29, 0), new DateTime(2025, 6, 9, 9, 31, 0));
        TestRunner.Equal(0, doneDue.Count, "本次已完成：不提醒");

        var canceledDue = ReminderPlanner.CollectDue(new[] { series }, new DateTime(2025, 6, 16, 9, 29, 0), new DateTime(2025, 6, 16, 9, 31, 0));
        TestRunner.Equal(0, canceledDue.Count, "本次已取消：不提醒");

        var normalDue = ReminderPlanner.CollectDue(new[] { series }, new DateTime(2025, 6, 23, 9, 29, 0), new DateTime(2025, 6, 23, 9, 31, 0));
        TestRunner.Equal(1, normalDue.Count, "其它次照常提醒");

        var next = ReminderPlanner.NextUpcoming(new[] { series }, new DateTime(2025, 6, 8, 0, 0, 0));
        TestRunner.NotNull(next, "下一次提醒存在");
        TestRunner.Equal(new DateTime(2025, 6, 23, 10, 0, 0), next!.Occurrence.Start, "下一次提醒跳过已完成 / 已取消的两次");

        var upcoming = ReminderPlanner.Upcoming(new[] { series }, new DateTime(2025, 6, 8, 0, 0, 0), count: 3);
        TestRunner.Check(upcoming.All(d => d.Occurrence.Start != new DateTime(2025, 6, 9, 10, 0, 0)
            && d.Occurrence.Start != new DateTime(2025, 6, 16, 10, 0, 0)), "「接下来」列表同样跳过");
    }

    /// <summary>工作日重复、开始时间落在周六：紧接着的周一不能被跳过。</summary>
    private static void WeekdaysStartingOnWeekend()
    {
        var item = new ScheduleItem
        {
            Title = "晨读",
            Start = new DateTime(2025, 6, 7, 7, 0, 0), // 周六
            Repeat = RepeatKind.Weekdays,
        };

        var starts = OccurrenceCalculator.EnumerateStarts(item, new DateTime(2025, 6, 7), new DateTime(2025, 6, 11, 23, 59, 0)).ToList();
        TestRunner.Equal(4, starts.Count, "周六起：6/7 6/9 6/10 6/11 共 4 次");
        TestRunner.Check(starts.Contains(new DateTime(2025, 6, 9, 7, 0, 0)), "紧接着的周一没有被跳过");
        TestRunner.Check(starts.Skip(1).All(s => s.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)), "之后只落在工作日");

        // 从周中开始的老行为保持不变
        var midweek = new ScheduleItem { Title = "站会", Start = new DateTime(2025, 6, 4, 9, 0, 0), Repeat = RepeatKind.Weekdays };
        var week = OccurrenceCalculator.EnumerateStarts(midweek, new DateTime(2025, 6, 4), new DateTime(2025, 6, 10, 23, 59, 0)).ToList();
        TestRunner.Equal(5, week.Count, "周三起到下周二共 5 个工作日");
        TestRunner.Equal(new DateTime(2025, 6, 9, 9, 0, 0), week[3], "周五之后是周一");

        // 估算起点后再展开（跳过很久以前的那一段），结果要与从头数一致
        var far = OccurrenceCalculator.EnumerateStarts(item, new DateTime(2025, 9, 1), new DateTime(2025, 9, 7, 23, 59, 0)).ToList();
        TestRunner.Equal(5, far.Count, "三个月后的一周仍是 5 个工作日");
        TestRunner.Equal(new DateTime(2025, 9, 1, 7, 0, 0), far[0], "从周一开始");
    }
}

using System.Text.Json.Nodes;
using System.Windows;
using Schedule.Core.Ai;
using Schedule.Core.Csv;
using Schedule.Core.Localization;
using Schedule.Core.Logging;
using Schedule.Core.Models;
using Schedule.Core.Scheduling;
using Schedule.Core.Services;

namespace Schedule.App.Services;

/// <summary>
/// 把 AI 的工具调用落到真实日程上。
///
/// 仓储、语音与 WPF 都要求 UI 线程访问，而对话是在后台线程推进的，
/// 因此这里所有操作都通过 <see cref="Invoke{T}"/> 切到 UI 线程（与本地接口同一套做法）。
/// </summary>
public sealed class ScheduleAiActions : IAiActions
{
    private readonly IAiAppContext _context;

    public ScheduleAiActions(IAiAppContext context) => _context = context;

    /// <summary>当前的 #1 / #2 编号表（每查一次列表就重新编号）。</summary>
    public AiItemReferences References { get; } = new();

    // ================= 查询 =================

    public AiToolResult ListItems(AiListQuery query) => Invoke(() =>
    {
        var now = DateTime.Now;
        var (from, to) = ResolveRange(query, now);

        References.Reset();

        var matched = new List<(ScheduleItem Item, ScheduleOccurrence Occurrence)>();

        foreach (var item in _context.Repository.Snapshot())
        {
            if (!query.IncludeDone && item.Status != ItemStatus.Pending) continue;

            if (!string.IsNullOrWhiteSpace(query.Category)
                && !string.Equals((item.Category ?? string.Empty).Trim(), query.Category!.Trim(), StringComparison.CurrentCultureIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(query.Keyword) && !MatchesKeyword(item, query.Keyword!)) continue;

            // 区间是左闭右开（显示为 to - 1 分钟），正好落在 to 上的那一次不算
            var occurrences = OccurrenceCalculator.ExpandWithOverrides(item, from, to)
                .Where(o => o.Start < to)
                .ToList();
            if (occurrences.Count == 0) continue;

            var head = occurrences.OrderBy(o => o.Start).First();
            matched.Add((head.Item, head));
        }

        var ordered = matched.OrderBy(m => m.Occurrence.Start).Take(Math.Clamp(query.Limit, 1, 100)).ToList();
        var array = new JsonArray();

        foreach (var (item, occurrence) in ordered)
        {
            var reference = References.Register(item.Id.ToString(), occurrence.SeriesStart, item.Title);
            array.Add(DescribeItem(item, occurrence, reference));
        }

        var payload = new JsonObject
        {
            ["count"] = ordered.Count,
            ["range"] = from.ToString("yyyy-MM-dd HH:mm") + " ~ " + to.AddMinutes(-1).ToString("yyyy-MM-dd HH:mm"),
            ["items"] = array,
        };

        if (ordered.Count == 0) payload["hint"] = Loc.T("这个范围里没有日程。", "No events in this range.");

        var summary = ordered.Count == 0
            ? Loc.T("这个范围里没有日程", "No events in this range")
            : Loc.F("查到 {0} 条日程：{1}", "Found {0} event(s): {1}",
                ordered.Count, string.Join(Loc.T("、", ", "), ordered.Take(3).Select(m => m.Item.Title)));

        return AiToolResult.Ok(payload.ToJsonString(AiJson.Options), summary);
    });

    // ================= 写入 =================

    public AiToolResult CreateItem(AiItemDraft draft) => Invoke(() =>
    {
        var start = ParseDate(draft.Start, DateTime.Today);
        if (start == null)
        {
            return AiToolResult.Error(Loc.F("开始时间无法识别：{0}。请用 2026-09-15 15:00 这种格式，也支持 明天15:00 / 下周三 上午10点。",
                "Cannot parse the start time: {0}. Use a format like 2026-09-15 15:00; the Chinese forms 明天15:00 / 下周三 上午10点 also work.",
                draft.Start));
        }

        var allDay = draft.AllDay ?? false;
        if (allDay) start = start.Value.Date;

        var end = ParseDate(draft.End, start.Value);
        if (end == null || end <= start.Value)
        {
            end = allDay ? start.Value.AddDays(1) : start.Value.AddHours(1);
        }

        var settings = _context.Settings;
        var offsets = draft.ReminderOffsets != null
            ? draft.ReminderOffsets.Where(o => o is >= 0 and <= 60 * 24 * 365).Distinct().OrderByDescending(o => o).ToList()
            : new List<int>(settings.DefaultReminderOffsets);

        var item = new ScheduleItem
        {
            Title = (draft.Title ?? string.Empty).Trim(),
            Start = start.Value,
            End = end,
            AllDay = allDay,
            Category = (draft.Category ?? string.Empty).Trim(),
            Notes = (draft.Notes ?? string.Empty).Trim(),
            VoiceText = (draft.VoiceText ?? string.Empty).Trim(),
            Color = EventColors.Normalize(draft.Color),
            Status = ParseStatus(draft.Status) ?? ItemStatus.Pending,
            ReminderEnabled = draft.ReminderOffsets != null ? offsets.Count > 0 : settings.DefaultReminderEnabled,
            ReminderOffsets = offsets,
            RemindBeforeMinutes = offsets.Count > 0 ? offsets.Min() : settings.DefaultRemindBeforeMinutes,
            Origin = ItemOrigin.Manual,
        };

        var errors = ScheduleItemValidator.Validate(item);
        if (errors.Count > 0) return AiToolResult.Error(Loc.F("新建失败：{0}", "Create failed: {0}", string.Join(Loc.T("；", "; "), errors)));

        _context.Repository.Add(item);
        _context.Repository.Save();
        LogAction("新建", item);

        var reference = References.Register(item.Id.ToString(), null, item.Title);

        return AiToolResult.Ok(new JsonObject
        {
            ["ok"] = true,
            ["ref"] = reference,
            ["summary"] = Loc.F("已新建日程：{0}", "New event created: {0}", item.Title),
            ["title"] = item.Title,
            ["start"] = item.Start.ToString("yyyy-MM-dd HH:mm"),
            ["end"] = item.End?.ToString("yyyy-MM-dd HH:mm"),
            ["reminders"] = item.ReminderEnabled ? ReminderText(item) : Loc.T("不提醒", "No reminder"),
        }.ToJsonString(AiJson.Options), Loc.F("已新建「{0}」{1}", "Created \"{0}\" {1}", item.Title, item.Start.ToString("MM-dd HH:mm")));
    });

    public AiToolResult UpdateItem(string reference, AiItemDraft draft) => Invoke(() =>
    {
        var item = ResolveItem(reference, out var target, out var error);
        if (item == null || target == null) return error!;

        var notes = new List<string>();

        if (draft.Title != null)
        {
            if (string.IsNullOrWhiteSpace(draft.Title)) return AiToolResult.Error(Loc.T("标题不能为空。", "Title cannot be empty."));
            item.Title = draft.Title.Trim();
            notes.Add(Loc.T("标题", "Title"));
        }

        if (draft.Start != null)
        {
            var start = ParseDate(draft.Start, item.Start);
            if (start == null) return AiToolResult.Error(Loc.F("开始时间无法识别：{0}", "Cannot parse the start time: {0}", draft.Start));

            var duration = item.End.HasValue && item.End.Value > item.Start ? item.End.Value - item.Start : TimeSpan.FromHours(1);
            var shifted = start.Value - item.Start;

            if (shifted != TimeSpan.Zero && item.HasOccurrenceEdits) item.Shift(shifted);

            item.Start = start.Value;
            if (draft.End == null) item.End = item.Start + duration;
            notes.Add(Loc.T("开始时间", "Start time"));
        }

        if (draft.End != null)
        {
            var end = ParseDate(draft.End, item.Start);
            if (end == null) return AiToolResult.Error(Loc.F("结束时间无法识别：{0}", "Cannot parse the end time: {0}", draft.End));
            if (end.Value <= item.Start) end = item.Start.AddHours(1);

            item.End = end;
            notes.Add(Loc.T("结束时间", "End time"));
        }

        if (draft.AllDay.HasValue)
        {
            item.AllDay = draft.AllDay.Value;
            if (item.AllDay)
            {
                item.Start = item.Start.Date;

                // 全天日程的结束是「次日 0 点」（不含）：已经落在 0 点上的结束时间不能再往后推一天，
                // 否则对本来就是全天的日程再设一次「全天」会让它凭空多出一天
                if (item.End.HasValue)
                {
                    var end = item.End.Value;
                    item.End = end.TimeOfDay == TimeSpan.Zero && end.Date > item.Start ? end.Date : end.Date.AddDays(1);
                }
            }

            notes.Add(Loc.T("全天", "All day"));
        }

        if (draft.Category != null)
        {
            item.Category = draft.Category.Trim();
            notes.Add(Loc.T("分类", "Category"));
        }

        if (draft.Notes != null)
        {
            item.Notes = draft.Notes;
            notes.Add(Loc.T("备注", "Notes"));
        }

        if (draft.VoiceText != null)
        {
            item.VoiceText = draft.VoiceText.Trim();
            notes.Add(Loc.T("播报文案", "Voice text"));
        }

        if (draft.Color != null)
        {
            item.Color = EventColors.Normalize(draft.Color);
            notes.Add(Loc.T("颜色", "Color"));
        }

        if (draft.Status != null)
        {
            var status = ParseStatus(draft.Status);
            if (status == null) return AiToolResult.Error(Loc.T("状态只能是 pending / done / cancelled（或 待办 / 已完成 / 已取消）。",
                "Status must be pending / done / cancelled (or 待办 / 已完成 / 已取消)."));
            item.Status = status.Value;
            notes.Add(Loc.T("状态", "Status"));
        }

        if (draft.ReminderOffsets != null)
        {
            var offsets = draft.ReminderOffsets.Where(o => o is >= 0 and <= 60 * 24 * 365).Distinct().OrderByDescending(o => o).ToList();
            item.ReminderOffsets = offsets;
            item.ReminderEnabled = offsets.Count > 0;
            item.RemindBeforeMinutes = offsets.Count > 0 ? offsets.Min() : item.RemindBeforeMinutes;
            item.PruneFiredReminders();
            notes.Add(Loc.T("提醒档位", "Reminder offsets"));
        }

        var errors = ScheduleItemValidator.Validate(item);
        if (errors.Count > 0) return AiToolResult.Error(Loc.F("修改失败：{0}", "Update failed: {0}", string.Join(Loc.T("；", "; "), errors)));

        item.UpdatedAt = DateTime.Now;
        _context.Repository.Update(item);
        _context.Repository.Save();
        LogAction("修改", item);

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["summary"] = Loc.F("已修改：{0}", "Updated: {0}", string.Join(Loc.T("、", ", "), notes)),
            ["ref"] = References.Register(item.Id.ToString(), target.OccurrenceStart, item.Title),
            ["title"] = item.Title,
            ["start"] = item.Start.ToString("yyyy-MM-dd HH:mm"),
            ["end"] = item.End?.ToString("yyyy-MM-dd HH:mm"),
        };

        if (item.Repeat != RepeatKind.None)
        {
            payload["note"] = Loc.T("这是重复日程，内容 / 时间改动作用于整个系列。",
                "This is a repeating event; content and time changes apply to the whole series.");
        }

        return AiToolResult.Ok(payload.ToJsonString(AiJson.Options),
            Loc.F("已修改「{0}」的{1}", "Updated \"{0}\": {1}", item.Title, string.Join(Loc.T("、", ", "), notes)));
    });

    public AiToolResult RescheduleItem(string reference, string newStart, string? newEnd) => Invoke(() =>
    {
        var item = ResolveItem(reference, out var target, out var error);
        if (item == null || target == null) return error!;

        var start = ParseDate(newStart, item.Start);
        if (start == null) return AiToolResult.Error(Loc.F("新的开始时间无法识别：{0}", "Cannot parse the new start time: {0}", newStart));

        if (item.AllDay) start = start.Value.Date;

        var duration = item.End.HasValue && item.End.Value > item.Start ? item.End.Value - item.Start : TimeSpan.FromHours(1);
        var end = ParseDate(newEnd, start.Value) ?? start.Value + duration;
        if (end <= start.Value) end = start.Value + duration;

        var onlyThisTime = item.Repeat != RepeatKind.None && target.OccurrenceStart.HasValue;

        if (onlyThisTime)
        {
            var occurrenceStart = target.OccurrenceStart!.Value;
            var effective = OccurrenceCalculator.Create(item, occurrenceStart).Item.Clone();
            effective.Start = start.Value;
            effective.End = end;
            effective.RemindAtOverride = null;

            item.UpsertOverride(OccurrenceOverride.FromItem(occurrenceStart, effective, item));
        }
        else
        {
            var delta = start.Value - item.Start;

            // 整体平移：已记录的「仅本次」例外键一起搬走，否则改期后全都对不上
            if (delta != TimeSpan.Zero && item.HasOccurrenceEdits) item.Shift(delta);

            item.Start = start.Value;
            item.End = end;
        }

        var errors = ScheduleItemValidator.Validate(item);
        if (errors.Count > 0) return AiToolResult.Error(Loc.F("改期失败：{0}", "Reschedule failed: {0}", string.Join(Loc.T("；", "; "), errors)));

        item.UpdatedAt = DateTime.Now;
        _context.Repository.Update(item);
        _context.Repository.Save();
        LogAction(onlyThisTime ? "改期（仅这一次）" : "改期", item);

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["title"] = item.Title,
            ["start"] = start.Value.ToString("yyyy-MM-dd HH:mm"),
            ["end"] = end.ToString("yyyy-MM-dd HH:mm"),
            ["scope"] = onlyThisTime ? Loc.T("仅这一次", "This occurrence only") : Loc.T("整个日程", "The whole event"),
            ["summary"] = Loc.F("已改到 {0}{1}", "Moved to {0}{1}", start.Value.ToString("MM-dd HH:mm"),
                onlyThisTime ? Loc.T("（只改这一次）", " (this occurrence only)") : string.Empty),
        };

        return AiToolResult.Ok(payload.ToJsonString(AiJson.Options), payload["summary"]!.GetValue<string>());
    });

    public AiToolResult DeleteItem(string reference) => Invoke(() =>
    {
        var target = References.TryResolve(reference);
        if (target == null) return AiToolResult.Error(References.DescribeUnknown(reference));

        if (!Guid.TryParse(target.Id, out var id)) return AiToolResult.Error(Loc.F("日程 id 不合法：{0}", "Invalid event id: {0}", target.Id));

        var item = _context.Repository.Find(id);
        if (item == null) return AiToolResult.Error(Loc.T("这条日程已经不存在了（可能刚被删掉）。",
            "This event no longer exists (it may have just been deleted)."));

        var title = item.Title;

        if (item.Repeat != RepeatKind.None && target.OccurrenceStart.HasValue)
        {
            item.ExcludeOccurrence(target.OccurrenceStart.Value);
            item.UpdatedAt = DateTime.Now;
            _context.Repository.Update(item);
            _context.Repository.Save();
            LogAction("删除本次", item);

            return AiToolResult.Ok(new JsonObject
            {
                ["ok"] = true,
                ["scope"] = Loc.T("仅这一次", "This occurrence only"),
                ["summary"] = Loc.F("已删除 {0} 这一次，其它发生不受影响",
                    "Deleted the occurrence on {0}; other occurrences are unaffected",
                    target.OccurrenceStart.Value.ToString("MM-dd HH:mm")),
            }.ToJsonString(AiJson.Options), Loc.F("已删除「{0}」的这一次", "Deleted this occurrence of \"{0}\"", title));
        }

        _context.Repository.Remove(item.Id);
        _context.Repository.Save();
        LogAction("删除", item);

        return AiToolResult.Ok(new JsonObject
        {
            ["ok"] = true,
            ["scope"] = item.Repeat == RepeatKind.None
                ? Loc.T("整条日程", "The whole event")
                : Loc.T("整个系列", "The whole series"),
            ["summary"] = Loc.F("已删除：{0}", "Deleted: {0}", title),
        }.ToJsonString(AiJson.Options), Loc.F("已删除「{0}」", "Deleted \"{0}\"", title));
    });

    public AiToolResult SetStatus(string reference, string status) => Invoke(() =>
    {
        var item = ResolveItem(reference, out _, out var error);
        if (item == null) return error!;

        var parsed = ParseStatus(status);
        if (parsed == null) return AiToolResult.Error(Loc.T("状态只能是 pending / done / cancelled（或 待办 / 已完成 / 已取消）。",
            "Status must be pending / done / cancelled (or 待办 / 已完成 / 已取消)."));

        item.Status = parsed.Value;
        item.UpdatedAt = DateTime.Now;
        _context.Repository.Update(item);
        _context.Repository.Save();
        LogAction("标记 " + StatusText(parsed.Value), item);

        return AiToolResult.Ok(new JsonObject
        {
            ["ok"] = true,
            ["title"] = item.Title,
            ["status"] = StatusText(parsed.Value),
            ["summary"] = Loc.F("已把「{0}」标记为{1}", "Marked \"{0}\" as {1}", item.Title, StatusText(parsed.Value)),
        }.ToJsonString(AiJson.Options), Loc.F("已把「{0}」标记为{1}", "Marked \"{0}\" as {1}", item.Title, StatusText(parsed.Value)));
    });

    public AiToolResult NextReminders(int count) => Invoke(() =>
    {
        var items = _context.Repository.Snapshot();
        var upcoming = ReminderPlanner.Upcoming(items, DateTime.Now, Math.Clamp(count, 1, 50));

        var array = new JsonArray();
        foreach (var due in upcoming)
        {
            var reference = References.Register(due.Occurrence.Series.Id.ToString(), due.Occurrence.SeriesStart, due.Item.Title);
            array.Add(new JsonObject
            {
                ["ref"] = reference,
                ["title"] = due.Item.Title,
                ["start"] = due.Occurrence.Start.ToString("yyyy-MM-dd HH:mm"),
                ["fireAt"] = due.Plan.FireAt.ToString("yyyy-MM-dd HH:mm"),
                ["offset"] = due.Plan.OffsetText,
                ["category"] = string.IsNullOrWhiteSpace(due.Item.Category) ? null : due.Item.Category,
            });
        }

        var payload = new JsonObject
        {
            ["count"] = upcoming.Count,
            ["now"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            ["reminders"] = array,
        };

        return AiToolResult.Ok(payload.ToJsonString(AiJson.Options),
            upcoming.Count == 0
                ? Loc.T("接下来没有提醒", "No upcoming reminders")
                : Loc.F("接下来 {0} 个提醒", "{0} upcoming reminders", upcoming.Count));
    });

    public AiToolResult AppInfo() => Invoke(() =>
    {
        var items = _context.Repository.Snapshot();
        var today = items.Count(i => OccurrenceCalculator.ExpandWithOverrides(i, DateTime.Today, DateTime.Today.AddDays(1).AddTicks(-1)).Count > 0);

        var payload = new JsonObject
        {
            ["app"] = "日程助手 ScheduleApp",
            ["version"] = _context.Version,
            ["dataDirectory"] = _context.DataDirectory,
            ["itemCount"] = items.Count,
            ["todayCount"] = today,
            ["pendingCount"] = items.Count(i => i.Status == ItemStatus.Pending),
            ["theme"] = Schedule.App.Services.ThemeService.Describe(_context.Settings.Theme),
            ["model"] = _context.Settings.AiModel,
            ["baseUrl"] = OpenAiCompatibleClient.Normalize(_context.Settings.AiBaseUrl),
            ["now"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
        };

        return AiToolResult.Ok(payload.ToJsonString(AiJson.Options),
            Loc.F("共 {0} 条日程，今天 {1} 条", "{0} events in total, {1} today", items.Count, today));
    });

    public AiToolResult SetTheme(string theme) => Invoke(() =>
    {
        var parsed = Schedule.App.Services.ThemeService.Parse(theme);
        if (parsed == null) return AiToolResult.Error(Loc.T("主题只能是 light / dark / system（或 浅色 / 夜间 / 跟随系统）。",
            "Theme must be light / dark / system (or 浅色 / 夜间 / 跟随系统)."));

        _context.Settings.Theme = parsed.Value;
        _context.SaveSettings();

        return AiToolResult.Ok(new JsonObject
        {
            ["ok"] = true,
            ["theme"] = Schedule.App.Services.ThemeService.Describe(parsed.Value),
            ["summary"] = Loc.F("主题已切换为{0}", "Theme switched to {0}", Schedule.App.Services.ThemeService.Describe(parsed.Value)),
        }.ToJsonString(AiJson.Options), Loc.F("主题已切换为{0}", "Theme switched to {0}", Schedule.App.Services.ThemeService.Describe(parsed.Value)));
    });

    // ================= 内部工具 =================

    private ScheduleItem? ResolveItem(string reference, out AiReferenceTarget? target, out AiToolResult? error)
    {
        target = References.TryResolve(reference);
        error = null;

        if (target == null)
        {
            error = AiToolResult.Error(References.DescribeUnknown(reference));
            return null;
        }

        if (!Guid.TryParse(target.Id, out var id))
        {
            error = AiToolResult.Error(Loc.F("日程 id 不合法：{0}", "Invalid event id: {0}", target.Id));
            return null;
        }

        var item = _context.Repository.Find(id);
        if (item == null)
        {
            error = AiToolResult.Error(Loc.T("这条日程已经不存在了（可能刚被删掉）。请重新 list_items。",
                "This event no longer exists (it may have just been deleted). Please call list_items again."));
            return null;
        }

        return item;
    }

    private static (DateTime From, DateTime To) ResolveRange(AiListQuery query, DateTime now)
    {
        if (!string.IsNullOrWhiteSpace(query.Date))
        {
            var day = ParseDate(query.Date, now) ?? now;
            return (day.Date, day.Date.AddDays(1));
        }

        var from = ParseDate(query.From, now) ?? now;
        var to = ParseDate(query.To, from.AddDays(30)) ?? from.AddDays(30);

        // 只给了日期（没有时间）就理解成"含当天整天"
        if (to.TimeOfDay == TimeSpan.Zero) to = to.Date.AddDays(1);
        if (to <= from) to = from.AddDays(1);

        return (from, to);
    }

    /// <summary>宽容解析时间：支持 2026-09-15 15:00、明天15:00、下周三上午10点 等写法。</summary>
    public static DateTime? ParseDate(string? text, DateTime fallback)
        => FlexibleDateTime.TryParse(text, out var parsed, fallback) ? parsed : null;

    private static bool MatchesKeyword(ScheduleItem item, string keyword)
    {
        var needle = keyword.Trim();
        if (needle.Length == 0) return true;

        return Contains(item.Title, needle) || Contains(item.Notes, needle) || Contains(item.Category, needle);

        static bool Contains(string? text, string needle)
            => !string.IsNullOrEmpty(text) && text.Contains(needle, StringComparison.CurrentCultureIgnoreCase);
    }

    private static JsonObject DescribeItem(ScheduleItem item, ScheduleOccurrence occurrence, string reference)
    {
        var node = new JsonObject
        {
            ["ref"] = reference,
            ["title"] = item.Title,
            ["start"] = occurrence.Start.ToString("yyyy-MM-dd HH:mm"),
            ["end"] = occurrence.End.ToString("yyyy-MM-dd HH:mm"),
            ["status"] = StatusText(item.Status),
        };

        if (item.AllDay) node["allDay"] = true;
        if (!string.IsNullOrWhiteSpace(item.Category)) node["category"] = item.Category;

        var repeat = RepeatText(item);
        if (repeat.Length > 0) node["repeat"] = repeat;

        node["reminders"] = item.ReminderEnabled ? ReminderText(item) : Loc.T("不提醒", "No reminder");

        if (!string.IsNullOrWhiteSpace(item.Notes)) node["notes"] = Shorten(item.Notes, 80);

        return node;
    }

    private static string RepeatText(ScheduleItem item) => item.Repeat switch
    {
        RepeatKind.None => string.Empty,
        RepeatKind.Daily => item.RepeatInterval > 1
            ? Loc.F("每 {0} 天", "Every {0} days", item.RepeatInterval)
            : Loc.T("每天", "Daily"),
        RepeatKind.Weekdays => Loc.T("每个工作日", "Every weekday"),
        RepeatKind.Weekly => (item.RepeatInterval > 1
                ? Loc.F("每 {0} 周", "Every {0} weeks", item.RepeatInterval)
                : Loc.T("每周", "Weekly"))
            + (item.RepeatWeekdays.Count > 0
                ? Loc.F("（{0}）", " ({0})", string.Join(Loc.T("、", ", "), item.RepeatWeekdays.OrderBy(d => d).Select(WeekdayText)))
                : string.Empty),
        RepeatKind.Monthly => item.RepeatInterval > 1
            ? Loc.F("每 {0} 个月", "Every {0} months", item.RepeatInterval)
            : Loc.T("每月", "Monthly"),
        RepeatKind.Yearly => item.RepeatInterval > 1
            ? Loc.F("每 {0} 年", "Every {0} years", item.RepeatInterval)
            : Loc.T("每年", "Yearly"),
        _ => string.Empty,
    };

    private static string WeekdayText(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => Loc.T("周一", "Mon"),
        DayOfWeek.Tuesday => Loc.T("周二", "Tue"),
        DayOfWeek.Wednesday => Loc.T("周三", "Wed"),
        DayOfWeek.Thursday => Loc.T("周四", "Thu"),
        DayOfWeek.Friday => Loc.T("周五", "Fri"),
        DayOfWeek.Saturday => Loc.T("周六", "Sat"),
        _ => Loc.T("周日", "Sun"),
    };

    private static string ReminderText(ScheduleItem item)
    {
        var offsets = item.NormalizedOffsets();
        if (offsets.Count == 0)
        {
            return item.RemindAtOverride.HasValue
                ? Loc.F("指定时刻 {0}", "At {0}", item.RemindAtOverride.Value.ToString("MM-dd HH:mm"))
                : Loc.T("无", "None");
        }

        // DescribeOffset 自己已经带「提前」前缀，这里别再加一次（否则会变成「提前 提前 30 分钟」）
        return string.Join(" / ", offsets.Select(ReminderPlan.DescribeOffset));
    }

    private static string StatusText(ItemStatus status) => status switch
    {
        ItemStatus.Done => Loc.T("已完成", "Done"),
        ItemStatus.Canceled => Loc.T("已取消", "Cancelled"),
        _ => Loc.T("待办", "To do"),
    };

    private static ItemStatus? ParseStatus(string? text) => (text ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "pending" or "todo" or "待办" or "未完成" => ItemStatus.Pending,
        "done" or "completed" or "complete" or "已完成" or "完成" => ItemStatus.Done,
        "cancelled" or "canceled" or "已取消" or "取消" => ItemStatus.Canceled,
        _ => null,
    };

    private static string Shorten(string text, int max)
    {
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= max ? single : single.Substring(0, max) + "…";
    }

    private void LogAction(string action, ScheduleItem item)
    {
        if (!_context.Settings.AiLogActions) return;
        AppLog.Info("AI " + action + "：" + item.Title + " @ " + item.Start.ToString("yyyy-MM-dd HH:mm"));
    }

    /// <summary>切到 UI 线程执行（仓储与 WPF 都要求同线程）。</summary>
    private static T Invoke<T>(Func<T> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) return action();

        return dispatcher.Invoke(action);
    }
}

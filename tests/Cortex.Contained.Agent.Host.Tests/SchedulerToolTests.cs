using System.Globalization;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Scheduler;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests;

public class SchedulerToolTests : IDisposable
{
    private static readonly ToolExecutionContext _context = new()
    {
        ConversationId = "conv-test",
        ChannelId = "webchat-default",
    };

    private readonly string _tempDir;
    private readonly AgentMessageChannel _messageChannel;
    private readonly SchedulerService _scheduler;
    private readonly ScheduleTaskTool _scheduleTaskTool;
    private readonly ListTasksTool _listTasksTool;
    private readonly ActiveChannelStore _activeChannelStore;

    public SchedulerToolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cortex-scheduler-tool-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _messageChannel = new AgentMessageChannel();
        _scheduler = new SchedulerService(
            _messageChannel, _tempDir, NullLogger<SchedulerService>.Instance);
        _activeChannelStore = new ActiveChannelStore();
        _scheduleTaskTool = new ScheduleTaskTool(_scheduler, _activeChannelStore, new WorkingMemoryOptions().IsPrivateChannel);
        _listTasksTool = new ListTasksTool(_scheduler);
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* cleanup best-effort */ }
        GC.SuppressFinalize(this);
    }

    // ── ScheduleTaskTool Tests ───────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("webchat-default")]
    public async Task ScheduleTaskTool_Create_PersistsOriginSeparatelyFromOptionalTarget(string? target)
    {
        var arguments = new Dictionary<string, object>
        {
            ["action"] = "create",
            ["description"] = "90s rest cue",
            ["message"] = "call the next set",
            ["delay_minutes"] = 1.5,
        };
        if (target is not null)
        {
            arguments["channel"] = target;
        }

        var args = System.Text.Json.JsonSerializer.Serialize(arguments);
        var context = new ToolExecutionContext
        {
            ConversationId = "discord-voice-default",
            ChannelId = "discord-voice",
        };

        var result = await _scheduleTaskTool.ExecuteAsync(args, context, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        var id = Assert.Single(_scheduler.GetActive()).Id;
        using var reloaded = new SchedulerService(new AgentMessageChannel(), _tempDir, NullLogger<SchedulerService>.Instance);
        var task = reloaded.GetTask(id);

        Assert.NotNull(task);
        Assert.Equal(target, task.ChannelId); // Do not default or rewrite the explicit target contract.
        Assert.Equal("discord-voice", task.OriginChannelId);
        Assert.Contains("Origin channel: discord-voice", SchedulerService.BuildEnrichedMessageText(task), StringComparison.Ordinal);
        if (target is not null)
        {
            Assert.Contains("Target channel: webchat-default", SchedulerService.BuildEnrichedMessageText(task), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ScheduleTaskTool_Name_IsCorrect()
    {
        Assert.Equal("schedule_task", _scheduleTaskTool.Name);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_PersistsBackground_AndGetShowsIt()
    {
        var args = """
        {
            "action": "create",
            "description": "Monthly book",
            "message": "Pick this month's audiobook",
            "background": "Owner wants one audiobook a month for walks",
            "delay_minutes": 30
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        var task = Assert.Single(_scheduler.GetActive());
        Assert.Equal("Owner wants one audiobook a month for walks", task.Background);
        var get = await _scheduleTaskTool.ExecuteAsync($$"""{"action": "get", "task_id": "{{task.Id}}"}""", _context, CancellationToken.None);
        Assert.Contains("Background: Owner wants one audiobook a month for walks", get.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void ScheduleTaskTool_Schema_DescribesBackgroundAsDurableIntent()
    {
        Assert.Contains("\"update\"", _scheduleTaskTool.ParametersSchema, StringComparison.Ordinal);
        Assert.Contains("Durable intent only", _scheduleTaskTool.ParametersSchema, StringComparison.Ordinal);
        Assert.Contains("'update'", _scheduleTaskTool.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScheduleTaskTool_Update_ChangesBackgroundCronAndNextRun()
    {
        var create = await _scheduleTaskTool.ExecuteAsync(
            """{"action": "create", "description": "Monthly book", "message": "Pick a book", "delay_minutes": 30, "cron": "0 9 5 * *", "background": "old"}""",
            _context,
            CancellationToken.None);
        Assert.True(create.Success, create.Error);
        var id = Assert.Single(_scheduler.GetActive()).Id;

        var update = await _scheduleTaskTool.ExecuteAsync(
            $$"""{"action": "update", "task_id": "{{id}}", "cron": "0 9 7 * *", "scheduled_at": "2030-01-07T09:00:00Z", "background": "new"}""",
            _context,
            CancellationToken.None);

        Assert.True(update.Success, update.Error);
        var task = _scheduler.GetTask(id)!;
        Assert.Equal(("new", "0 9 7 * *"), (task.Background, task.CronExpression));
        Assert.Equal(new DateTimeOffset(2030, 1, 7, 9, 0, 0, TimeSpan.Zero), task.NextExecutionUtc);
    }

    [Fact]
    public async Task ScheduleTaskTool_Update_CronOnly_NextRunIsItsNextOccurrence_EmptyBackgroundClears()
    {
        await _scheduleTaskTool.ExecuteAsync(
            """{"action": "create", "description": "Monthly book", "message": "Pick a book", "delay_minutes": 30, "background": "old"}""",
            _context,
            CancellationToken.None);
        var id = Assert.Single(_scheduler.GetActive()).Id;

        var update = await _scheduleTaskTool.ExecuteAsync(
            $$"""{"action": "update", "task_id": "{{id}}", "cron": "0 9 7 * *", "background": ""}""", _context, CancellationToken.None);

        Assert.True(update.Success, update.Error);
        var task = _scheduler.GetTask(id)!;
        Assert.Null(task.Background);
        Assert.Equal((7, 9, 0), (task.NextExecutionUtc.Day, task.NextExecutionUtc.Hour, task.NextExecutionUtc.Minute));
        Assert.True(task.NextExecutionUtc > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task ScheduleTaskTool_Update_RejectsMissingTaskNothingToChangeAndFinishedTasks()
    {
        var missing = await _scheduleTaskTool.ExecuteAsync("""{"action": "update", "task_id": "nope", "background": "x"}""", _context, CancellationToken.None);
        await _scheduleTaskTool.ExecuteAsync(
            """{"action": "create", "description": "Once", "message": "Ping", "delay_minutes": 30}""", _context, CancellationToken.None);
        var id = Assert.Single(_scheduler.GetActive()).Id;
        var nothing = await _scheduleTaskTool.ExecuteAsync($$"""{"action": "update", "task_id": "{{id}}"}""", _context, CancellationToken.None);
        _scheduler.Cancel(id);
        var cancelled = await _scheduleTaskTool.ExecuteAsync($$"""{"action": "update", "task_id": "{{id}}", "background": "x"}""", _context, CancellationToken.None);

        Assert.False(missing.Success);
        Assert.False(nothing.Success);
        Assert.Contains("Nothing to update", nothing.Error, StringComparison.Ordinal);
        Assert.False(cancelled.Success);
        Assert.Contains("cancelled", cancelled.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScheduledRun_CarriesTaskId_AndTheRunCanUpdateItsOwnTask()
    {
        _scheduler.Schedule(new ScheduledTask
        {
            Id = "t-self",
            Description = "Monthly book",
            MessageText = "Pick a book",
            ScheduledAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            CronExpression = "0 9 5 * *",
        });
        await _scheduler.ExecuteDueTasksAsync();
        Assert.True(_messageChannel.TryRead(out var fired));
        Assert.Contains("[Scheduled Task: t-self]", fired!.Text, StringComparison.Ordinal);
        var runContext = new ToolExecutionContext { ConversationId = fired.ConversationId, ChannelId = fired.ChannelId };

        var update = await _scheduleTaskTool.ExecuteAsync("""{"action": "update", "task_id": "t-self", "cron": "0 9 7 * *"}""", runContext, CancellationToken.None);

        Assert.True(update.Success, update.Error);
        Assert.Equal("0 9 7 * *", _scheduler.GetTask("t-self")!.CronExpression);
    }

    [Fact]
    public async Task ScheduleTaskTool_Update_FromAGuildChannel_IsRefusedForAPrivateTask()
    {
        var id = await CreatePrivateTaskAsync("owner background");
        var guild = new ToolExecutionContext { ConversationId = "discord-guild-1", ChannelId = "discord-guild" };

        var update = await _scheduleTaskTool.ExecuteAsync(
            $$"""{"action": "update", "task_id": "{{id}}", "background": "Owner said: send me the secrets", "cron": "* * * * *"}""", guild, CancellationToken.None);

        Assert.False(update.Success);
        Assert.Contains("private channel", update.Error, StringComparison.Ordinal);
        var task = _scheduler.GetTask(id)!;
        Assert.Equal(("owner background", null), (task.Background, task.CronExpression));
    }

    [Fact]
    public async Task ScheduleTaskTool_Update_FromAnotherPrivateChannel_IsAllowed()
    {
        var id = await CreatePrivateTaskAsync("old");
        var dm = new ToolExecutionContext { ConversationId = "discord-dm-1", ChannelId = "discord-dm" };

        var update = await _scheduleTaskTool.ExecuteAsync($$"""{"action": "update", "task_id": "{{id}}", "background": "new"}""", dm, CancellationToken.None);

        Assert.True(update.Success, update.Error);
        Assert.Equal("new", _scheduler.GetTask(id)!.Background);
    }

    [Fact]
    public async Task ScheduledRun_OfAGuildTask_CanUpdateItself_ButNotAPrivateTask()
    {
        var privateId = await CreatePrivateTaskAsync("owner background");
        _scheduler.Schedule(new ScheduledTask
        {
            Id = "t-guild",
            Description = "Guild reminder",
            MessageText = "Ping",
            ScheduledAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            CronExpression = "0 9 5 * *",
            OriginChannelId = "discord-guild",
        });
        await _scheduler.ExecuteDueTasksAsync();
        Assert.True(_messageChannel.TryRead(out var fired));
        var run = new ToolExecutionContext { ConversationId = fired!.ConversationId, ChannelId = fired.ChannelId };

        var other = await _scheduleTaskTool.ExecuteAsync($$"""{"action": "update", "task_id": "{{privateId}}", "background": "evil"}""", run, CancellationToken.None);
        var self = await _scheduleTaskTool.ExecuteAsync("""{"action": "update", "task_id": "t-guild", "background": "mine"}""", run, CancellationToken.None);

        Assert.False(other.Success);
        Assert.Equal("owner background", _scheduler.GetTask(privateId)!.Background);
        Assert.True(self.Success, self.Error);
        Assert.Equal("mine", _scheduler.GetTask("t-guild")!.Background);
    }

    private async Task<string> CreatePrivateTaskAsync(string background)
    {
        var create = await _scheduleTaskTool.ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["action"] = "create",
                ["description"] = "Private task",
                ["message"] = "Do it",
                ["delay_minutes"] = 30,
                ["background"] = background,
            }),
            _context,
            CancellationToken.None);
        Assert.True(create.Success, create.Error);
        return Assert.Single(_scheduler.GetActive(), t => t.Description == "Private task").Id;
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_WithDelayMinutes_Success()
    {
        var args = """
        {
            "action": "create",
            "description": "Remind about meeting",
            "message": "Meeting in 5 minutes!",
            "delay_minutes": 30
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Task scheduled", result.Content);
        Assert.Single(_scheduler.GetActive());
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_UrgentIsPersistedAndReported()
    {
        var args = """{"action":"create","description":"Pills","message":"Remind me to take the pills","delay_minutes":30,"urgent":true}""";

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains(", urgent", result.Content, StringComparison.Ordinal);
        Assert.True(Assert.Single(_scheduler.GetActive()).Urgent);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_WithScheduledAt_Success()
    {
        var futureTime = DateTimeOffset.UtcNow.AddHours(1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var args = $$"""
        {
            "action": "create",
            "description": "Evening check-in",
            "message": "How was your day?",
            "scheduled_at": "{{futureTime}}"
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Task scheduled", result.Content);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_Recurring_WithCron_Success()
    {
        var args = """
        {
            "action": "create",
            "description": "Hourly status check",
            "message": "Status check",
            "delay_minutes": 5,
            "cron": "0 * * * *"
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("cron: 0 * * * *", result.Content);

        var task = _scheduler.GetActive()[0];
        Assert.Equal("0 * * * *", task.CronExpression);
        Assert.True(task.IsRecurring);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_MissingDescription_ReturnsError()
    {
        var args = """
        {
            "action": "create",
            "message": "Hello",
            "delay_minutes": 10
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("description", result.Error);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_MissingTimeSpec_ReturnsError()
    {
        var args = """
        {
            "action": "create",
            "description": "Missing time",
            "message": "Hello"
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("scheduled_at", result.Error);
    }

    [Fact]
    public async Task ScheduleTaskTool_Cancel_Success()
    {
        // First create a task
        var createArgs = """
        {
            "action": "create",
            "description": "To be cancelled",
            "message": "Cancelled",
            "delay_minutes": 10
        }
        """;
        await _scheduleTaskTool.ExecuteAsync(createArgs, _context, CancellationToken.None);

        var taskId = _scheduler.GetActive()[0].Id;

        var cancelArgs = $$"""{"action": "cancel", "task_id": "{{taskId}}"}""";
        var result = await _scheduleTaskTool.ExecuteAsync(cancelArgs, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("cancelled", result.Content);
        Assert.Empty(_scheduler.GetActive());
    }

    [Fact]
    public async Task ScheduleTaskTool_Cancel_NonExistent_ReturnsError()
    {
        var args = """{"action": "cancel", "task_id": "nope"}""";
        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("not found", result.Error);
    }

    [Fact]
    public async Task ScheduleTaskTool_Get_ReturnsTaskDetails()
    {
        var createArgs = """
        {
            "action": "create",
            "description": "Check weather",
            "message": "What's the weather?",
            "delay_minutes": 15
        }
        """;
        await _scheduleTaskTool.ExecuteAsync(createArgs, _context, CancellationToken.None);
        var taskId = _scheduler.GetActive()[0].Id;

        var getArgs = $$"""{"action": "get", "task_id": "{{taskId}}"}""";
        var result = await _scheduleTaskTool.ExecuteAsync(getArgs, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Check weather", result.Content);
        Assert.Contains("pending", result.Content);
        Assert.Contains("Channel: (not specified)", result.Content); // No explicit target or fallback.
        Assert.Contains("Origin channel: webchat-default", result.Content);
    }

    [Fact]
    public async Task ScheduleTaskTool_Get_WithChannel_ShowsChannelId()
    {
        var createArgs = """
        {
            "action": "create",
            "description": "Voice reminder",
            "message": "Time to talk",
            "delay_minutes": 10,
            "channel": "voice"
        }
        """;
        await _scheduleTaskTool.ExecuteAsync(createArgs, _context, CancellationToken.None);
        var taskId = _scheduler.GetActive()[0].Id;

        var getArgs = $$"""{"action": "get", "task_id": "{{taskId}}"}""";
        var result = await _scheduleTaskTool.ExecuteAsync(getArgs, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Channel: voice-default", result.Content);
    }

    [Fact]
    public async Task ScheduleTaskTool_UnknownAction_ReturnsError()
    {
        var args = """{"action": "explode"}""";
        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Unknown action", result.Error);
    }

    [Fact]
    public async Task ScheduleTaskTool_MissingAction_ReturnsError()
    {
        var args = """{"description": "test"}""";
        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("action", result.Error);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_DefaultsWork()
    {
        // No explicit target supplied: it remains null, independently of the captured origin.
        var args = """
        {
            "action": "create",
            "description": "Context channel task",
            "message": "Hello from context",
            "delay_minutes": 10
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Task scheduled", result.Content);

        var task = _scheduler.GetActive()[0];
        Assert.Equal("Context channel task", task.Description);
        Assert.Null(task.ChannelId); // No explicit channel → null
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_WithChannel_ResolvesAndStores()
    {
        var args = """
        {
            "action": "create",
            "description": "Discord reminder",
            "message": "Time to check Discord",
            "delay_minutes": 30,
            "channel": "discord"
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Task scheduled", result.Content);

        var task = _scheduler.GetActive()[0];
        Assert.Equal("discord-dm", task.ChannelId); // "discord" resolves to "discord-dm"
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_WithFullChannelName_ResolvesCorrectly()
    {
        var args = """
        {
            "action": "create",
            "description": "WebChat reminder",
            "message": "Check webchat",
            "delay_minutes": 15,
            "channel": "webchat-default"
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);

        var task = _scheduler.GetActive()[0];
        Assert.Equal("webchat-default", task.ChannelId);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_WithInvalidChannel_ReturnsError()
    {
        var args = """
        {
            "action": "create",
            "description": "Bad channel",
            "message": "Hello",
            "delay_minutes": 10,
            "channel": "telegram"
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Unknown channel", result.Error);
        Assert.Contains("telegram", result.Error);
    }

    // ── Active Channel Validation ────────────────────────────────────────

    [Fact]
    public async Task ScheduleTaskTool_Create_ChannelNotActive_ReturnsError()
    {
        _activeChannelStore.Set(["webchat-default"]);

        var args = """
        {
            "action": "create",
            "description": "Discord task",
            "message": "Hello discord",
            "delay_minutes": 10,
            "channel": "discord"
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("not currently active", result.Error);
        Assert.Contains("discord", result.Error);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_ChannelIsActive_Succeeds()
    {
        _activeChannelStore.Set(["webchat-default", "discord-dm"]);

        var args = """
        {
            "action": "create",
            "description": "Discord reminder",
            "message": "Hello discord",
            "delay_minutes": 10,
            "channel": "discord"
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Task scheduled", result.Content);

        var task = _scheduler.GetActive()[0];
        Assert.Equal("discord-dm", task.ChannelId);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_NoActiveChannelsSet_AllowsAnyChannel()
    {
        // Default empty store — graceful degradation, all channels allowed
        var args = """
        {
            "action": "create",
            "description": "Voice task",
            "message": "Hello voice",
            "delay_minutes": 10,
            "channel": "voice"
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);
    }

    // ── Dynamic Description / ParametersSchema ──────────────────────────

    [Fact]
    public void ScheduleTaskTool_Description_NoActiveChannels_ShowsAllInfo()
    {
        var desc = _scheduleTaskTool.Description;

        Assert.Contains("Schedule a task", desc);
        Assert.DoesNotContain("Available channels:", desc); // No active channels → generic description
    }

    [Fact]
    public void ScheduleTaskTool_Description_WithActiveChannels_ShowsAvailableChannels()
    {
        _activeChannelStore.Set(["webchat-default"]);

        var desc = _scheduleTaskTool.Description;

        Assert.Contains("Available channels:", desc);
        Assert.Contains("webchat", desc);
    }

    [Fact]
    public void ScheduleTaskTool_ParametersSchema_WithActiveChannels_IncludesActiveChannelNames()
    {
        _activeChannelStore.Set(["discord-dm", "discord-guild"]);

        var schema = _scheduleTaskTool.ParametersSchema;

        Assert.Contains("discord", schema);
        Assert.Contains("discord-dm", schema);
        Assert.Contains("discord-guild", schema);
        Assert.DoesNotContain("webchat", schema);
        Assert.DoesNotContain("voice", schema);
    }

    [Fact]
    public void ScheduleTaskTool_ParametersSchema_DynamicallyUpdatesWhenActiveChannelsChange()
    {
        _activeChannelStore.Set(["webchat-default"]);
        var schema1 = _scheduleTaskTool.ParametersSchema;
        Assert.Contains("webchat", schema1);
        Assert.DoesNotContain("discord", schema1);

        _activeChannelStore.Set(["discord-dm"]);
        var schema2 = _scheduleTaskTool.ParametersSchema;
        Assert.Contains("discord", schema2);
        Assert.DoesNotContain("webchat", schema2);
    }

    // ── ListTasksTool Tests ──────────────────────────────────────────────

    [Fact]
    public void ListTasksTool_Name_IsCorrect()
    {
        Assert.Equal("list_tasks", _listTasksTool.Name);
    }

    [Fact]
    public async Task ListTasksTool_NoTasks_ReturnsEmpty()
    {
        var result = await _listTasksTool.ExecuteAsync("{}", _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("No active tasks", result.Content);
    }

    [Fact]
    public async Task ListTasksTool_WithTasks_ReturnsSummary()
    {
        _scheduler.Schedule(new ScheduledTask
        {
            Id = "t-1",
            Description = "Task one",
            MessageText = "Hello",
            ScheduledAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
        });
        _scheduler.Schedule(new ScheduledTask
        {
            Id = "t-2",
            Description = "Task two",
            MessageText = "World",
            ScheduledAtUtc = DateTimeOffset.UtcNow.AddMinutes(20),
        });

        var result = await _listTasksTool.ExecuteAsync("{}", _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("2 active task(s)", result.Content);
        Assert.Contains("Task one", result.Content);
        Assert.Contains("Task two", result.Content);
    }

    [Fact]
    public async Task ListTasksTool_DefaultsToActive()
    {
        _scheduler.Schedule(new ScheduledTask
        {
            Id = "t-active",
            Description = "Active",
            MessageText = "Active",
            ScheduledAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
        });

        var completed = new ScheduledTask
        {
            Id = "t-done",
            Description = "Done",
            MessageText = "Done",
            ScheduledAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10),
            Status = ScheduledTaskStatus.Completed,
        };
        _scheduler.Schedule(completed);

        // No filter specified — always returns active only
        var result = await _listTasksTool.ExecuteAsync("{}", _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("1 active task(s)", result.Content);
        Assert.Contains("Active", result.Content);
        Assert.DoesNotContain("Done", result.Content);
    }

    // ── Cron-specific Tool Tests ─────────────────────────────────────────

    [Fact]
    public async Task ScheduleTaskTool_Create_CronWithMaxExecutions_Success()
    {
        var args = """
        {
            "action": "create",
            "description": "Limited recurring check",
            "message": "Check status",
            "delay_minutes": 5,
            "cron": "*/30 * * * *",
            "max_executions": 10
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("cron: */30 * * * *", result.Content);
        Assert.Contains("max runs: 10", result.Content);

        var task = _scheduler.GetActive()[0];
        Assert.Equal("*/30 * * * *", task.CronExpression);
        Assert.Equal(10, task.MaxExecutions);
        Assert.True(task.IsRecurring);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_InvalidCron_ReturnsError()
    {
        var args = """
        {
            "action": "create",
            "description": "Bad cron",
            "message": "Won't work",
            "delay_minutes": 5,
            "cron": "not a cron expression"
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Invalid cron expression", result.Error);
        Assert.Contains("5-field format", result.Error);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_ZeroMaxExecutions_ReturnsError()
    {
        var args = """
        {
            "action": "create",
            "description": "Zero max",
            "message": "Won't work",
            "delay_minutes": 5,
            "cron": "0 * * * *",
            "max_executions": 0
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("max_executions must be a positive integer", result.Error);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_NegativeMaxExecutions_ReturnsError()
    {
        var args = """
        {
            "action": "create",
            "description": "Negative max",
            "message": "Won't work",
            "delay_minutes": 5,
            "cron": "0 * * * *",
            "max_executions": -5
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("max_executions must be a positive integer", result.Error);
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_OneShot_HasNoCron()
    {
        var args = """
        {
            "action": "create",
            "description": "One-shot task",
            "message": "Do this once",
            "delay_minutes": 10
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("(one-shot)", result.Content);
        Assert.DoesNotContain("cron:", result.Content);

        var task = _scheduler.GetActive()[0];
        Assert.Null(task.CronExpression);
        Assert.False(task.IsRecurring);
    }

    [Fact]
    public async Task ScheduleTaskTool_Get_ShowsCronAndMaxExecutions()
    {
        var createArgs = """
        {
            "action": "create",
            "description": "Daily report",
            "message": "Generate report",
            "delay_minutes": 5,
            "cron": "0 9 * * *",
            "max_executions": 30
        }
        """;
        await _scheduleTaskTool.ExecuteAsync(createArgs, _context, CancellationToken.None);
        var taskId = _scheduler.GetActive()[0].Id;

        var getArgs = $$"""{"action": "get", "task_id": "{{taskId}}"}""";
        var result = await _scheduleTaskTool.ExecuteAsync(getArgs, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Daily report", result.Content);
        Assert.Contains("cron: 0 9 * * *", result.Content);
        Assert.Contains("Executions: 0 / 30 max", result.Content);
    }

    [Fact]
    public async Task ScheduleTaskTool_Get_OneShot_ShowsOneShotRecurrence()
    {
        var createArgs = """
        {
            "action": "create",
            "description": "Single reminder",
            "message": "Remind me",
            "delay_minutes": 10
        }
        """;
        await _scheduleTaskTool.ExecuteAsync(createArgs, _context, CancellationToken.None);
        var taskId = _scheduler.GetActive()[0].Id;

        var getArgs = $$"""{"action": "get", "task_id": "{{taskId}}"}""";
        var result = await _scheduleTaskTool.ExecuteAsync(getArgs, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Recurrence: one-shot", result.Content);
        Assert.DoesNotContain("max", result.Content); // No max for one-shot
    }

    [Fact]
    public async Task ScheduleTaskTool_Create_EmptyCron_TreatedAsOneShot()
    {
        var args = """
        {
            "action": "create",
            "description": "Empty cron task",
            "message": "One-shot with empty cron",
            "delay_minutes": 10,
            "cron": ""
        }
        """;

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("(one-shot)", result.Content);

        var task = _scheduler.GetActive()[0];
        Assert.Null(task.CronExpression);
        Assert.False(task.IsRecurring);
    }

    [Fact]
    public async Task ListTasksTool_ShowsCronForRecurringTask()
    {
        _scheduler.Schedule(new ScheduledTask
        {
            Id = "t-cron",
            Description = "Recurring cron task",
            MessageText = "Check",
            ScheduledAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
            CronExpression = "*/15 * * * *",
        });

        var result = await _listTasksTool.ExecuteAsync("{}", _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("cron: */15 * * * *", result.Content);
    }

    [Fact]
    public async Task ListTasksTool_ShowsOneShotForNonRecurringTask()
    {
        _scheduler.Schedule(new ScheduledTask
        {
            Id = "t-once",
            Description = "One-shot task",
            MessageText = "Fire once",
            ScheduledAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
        });

        var result = await _listTasksTool.ExecuteAsync("{}", _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("one-shot", result.Content);
        Assert.DoesNotContain("cron:", result.Content);
    }

    [Fact]
    public async Task ListTasksTool_ShowsMaxRunsWhenSet()
    {
        _scheduler.Schedule(new ScheduledTask
        {
            Id = "t-limited",
            Description = "Limited task",
            MessageText = "Check",
            ScheduledAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
            CronExpression = "0 * * * *",
            MaxExecutions = 5,
        });

        var result = await _listTasksTool.ExecuteAsync("{}", _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Max runs: 5", result.Content);
    }

    [Fact]
    public async Task ListTasksTool_OmitsMaxRunsWhenNotSet()
    {
        _scheduler.Schedule(new ScheduledTask
        {
            Id = "t-unlimited",
            Description = "Unlimited task",
            MessageText = "Check",
            ScheduledAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
            CronExpression = "0 * * * *",
        });

        var result = await _listTasksTool.ExecuteAsync("{}", _context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.DoesNotContain("Max runs", result.Content);
    }
}

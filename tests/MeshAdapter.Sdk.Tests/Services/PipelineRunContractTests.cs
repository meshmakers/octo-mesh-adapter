using System.Collections.Concurrent;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace MeshAdapter.Sdk.Tests.Services;

/// <summary>
///     What the <c>concurrency</c> setting promises, for every implementation of <see cref="ITriggerContext" />. An adapter
///     repository with a trigger context of its own runs a copy of this class against it. Self-contained for that reason.
///     This is that copy; the original is in octo-communication-sdk, tests/Sdk.Common.Tests/EtlDataPipeline.
/// </summary>
public abstract class PipelineRunContractTests
{
    private const string Tenant = "tenant";

    private readonly FakeTimeProvider _clock = new();
    private readonly ControlledOrchestrator _orchestrator = new();
    private readonly IPipelineExecutionReporter _reporter = A.Fake<IPipelineExecutionReporter>();
    private readonly Registry _registry = new();
    private readonly ServiceProvider _provider;
    private readonly RtEntityId _pipeline = NewPipeline();

    protected PipelineRunContractTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddPipelineRunGuard();
        services.AddSingleton<IEtlDataOrchestrator>(_orchestrator);
        services.AddSingleton(_reporter);
        services.AddSingleton(A.Fake<IPipelineDebugger>());
        services.AddSingleton(_registry.Service);
        // ReSharper disable once VirtualMemberCallInConstructor
        services.AddSingleton(CreateContextCreatorService());
        _provider = services.BuildServiceProvider();
        _registry.Add(_pipeline);
    }

    /// <summary>
    ///     The trigger context under test.
    /// </summary>
    protected abstract ITriggerContext CreateTriggerContext(IServiceProvider serviceProvider, string tenantId,
        OctoObjectId dataFlowRtId, RtEntityId pipelineRtEntityId, INodeContext nodeContext,
        IGlobalConfiguration globalConfiguration);

    /// <summary>
    ///     Creates the ETL context the trigger context asks for; its <c>Properties</c> must not be null.
    /// </summary>
    protected abstract IContextCreatorService CreateContextCreatorService();

    /// <summary>
    ///     Lets the next creation of an ETL context fail.
    /// </summary>
    protected abstract void FailNextEtlContext(Exception exception);

    [Fact]
    public async Task WithoutTheSetting_RunsOverlap()
    {
        var context = Context(null);

        await context.StartExecutePipelineAsync(Options());
        await context.StartExecutePipelineAsync(Options());

        await _orchestrator.UntilRunningAsync(2);
    }

    /// <summary>
    ///     Its caller gets the answer of the run, and the history its real end, also when the pipeline has left the registry.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(PipelineRunBusyBehavior.Wait, false)]
    [InlineData(PipelineRunBusyBehavior.Wait, true)]
    public async Task PipelineIsRemovedOrDeployedAgainDuringTheRun_ItsEndIsFound(PipelineRunBusyBehavior? whenBusy,
        bool isRegisteredAgain)
    {
        var context = Context(whenBusy);
        var run = await context.StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);

        await _registry.RemoveAsync(_pipeline);
        if (isRegisteredAgain)
        {
            _registry.Add(_pipeline);
        }

        var end = context.EndExecutePipelineAsync(run);
        Assert.False(end.IsCompleted);
        _orchestrator.Runs.First().End("answer");

        await Soon(end);
        Assert.Equal("answer", await end);
        AssertEndedOnce(run, PipelineExecutionStatus.Completed);
    }

    /// <summary>
    ///     A second look finds nothing, so nothing keeps the old pipeline alive once the run has ended.
    /// </summary>
    [Theory]
    [InlineData(PipelineExecutionStatus.Completed, false)]
    [InlineData(PipelineExecutionStatus.Failed, false)]
    [InlineData(PipelineExecutionStatus.Failed, true)]
    public async Task PipelineIsRemovedDuringTheRun_NothingIsKeptAfterItsEnd(PipelineExecutionStatus status,
        bool isCancelled)
    {
        var context = Context(null);
        var run = await context.StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        await _registry.RemoveAsync(_pipeline);

        if (status == PipelineExecutionStatus.Completed)
        {
            _orchestrator.Runs.First().End();
        }
        else
        {
            _orchestrator.Runs.First()
                .Fail(isCancelled ? new OperationCanceledException() : new InvalidOperationException("broken"));
        }

        var failure = await Record.ExceptionAsync(() => Soon(context.EndExecutePipelineAsync(run)));
        Assert.Equal(status == PipelineExecutionStatus.Failed, failure != null);
        AssertEndedOnce(run, status);

        await Record.ExceptionAsync(() => Soon(context.EndExecutePipelineAsync(run)));
        AssertEndedOnce(run, status);
    }

    [Fact]
    public async Task WithoutTheSetting_ACancelledTokenChangesNothing()
    {
        await Context(null).StartExecutePipelineAsync(CancellableOptions(new CancellationToken(true)));

        await _orchestrator.UntilRunningAsync(1);
    }

    [Fact]
    public async Task Reject_RunWithoutTheSettingIsActive_IsRefusedAndNothingRuns()
    {
        var active = await Context(null).StartExecutePipelineAsync(Options());

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() =>
            Context(PipelineRunBusyBehavior.Reject).StartExecutePipelineAsync(Options()));

        Assert.Equal(PipelineRunRefusedException.ActiveErrorCode, refusal.ErrorCode);
        Assert.Equal(active, refusal.ActiveRun?.PipelineExecutionId);
        await _orchestrator.UntilRunningAsync(1);
        Assert.Single(_orchestrator.Runs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_IsReportedAsAFailedRunUnlessTheTriggerAnswers(bool isAnswered)
    {
        await Context(null).StartExecutePipelineAsync(Options());

        await Assert.ThrowsAsync<PipelineRunRefusedException>(() =>
            Context(PipelineRunBusyBehavior.Reject).StartExecutePipelineAsync(Options(isAnswered)));

        AssertFailedRuns(isAnswered ? 0 : 1, PipelineRunRefusedException.ActiveErrorCode);
    }

    [Fact]
    public async Task Wait_StartsOnlyAfterTheActiveRunHasEnded()
    {
        var context = Context(PipelineRunBusyBehavior.Wait);
        await context.StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var waiting = context.StartExecutePipelineAsync(Options());
        Assert.False(waiting.IsCompleted);

        _orchestrator.Runs.First().End();

        await Soon(waiting);
        await _orchestrator.UntilRunningAsync(2);
        Assert.Equal(1, _orchestrator.MostActiveAtOnce);
    }

    [Fact]
    public async Task Wait_LongestWaitIsOver_IsAFailedRunAndNeverExecutes()
    {
        var context = Context(PipelineRunBusyBehavior.Wait);
        var active = await context.StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var waiting = context.StartExecutePipelineAsync(Options());

        _clock.Advance(TimeSpan.FromMinutes(10));

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Soon(waiting));
        Assert.Equal(PipelineRunRefusedException.WaitTimeoutErrorCode, refusal.ErrorCode);
        AssertFailedRuns(1, PipelineRunRefusedException.WaitTimeoutErrorCode);
        _orchestrator.Runs.First().End();
        await context.EndExecutePipelineAsync(active);
        await AssertIsFreeAsync();
        Assert.Equal(2, _orchestrator.Runs.Count);
    }

    [Fact]
    public async Task Wait_IsCancelled_IsLeftToTheTriggerAndNotReported()
    {
        using var stopping = new CancellationTokenSource();
        var context = Context(PipelineRunBusyBehavior.Wait);
        await context.StartExecutePipelineAsync(Options());
        var waiting = context.StartExecutePipelineAsync(CancellableOptions(stopping.Token));

        await stopping.CancelAsync();

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Soon(waiting));
        Assert.Equal(PipelineRunRefusedException.WaitCancelledErrorCode, refusal.ErrorCode);
        AssertFailedRuns(0);
    }

    [Fact]
    public async Task RunFails_NextOneCanStart()
    {
        var context = Context(PipelineRunBusyBehavior.Reject);
        var run = await context.StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);

        _orchestrator.Runs.First().Fail(new InvalidOperationException("broken"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.EndExecutePipelineAsync(run));
        await AssertIsFreeAsync();
    }

    [Fact]
    public async Task ContextOfTheRunCannotBeCreated_NextOneCanStart()
    {
        FailNextEtlContext(new InvalidOperationException("no database"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Context(PipelineRunBusyBehavior.Reject).StartExecutePipelineAsync(Options()));

        await AssertIsFreeAsync();
    }

    [Fact]
    public async Task StartCannotBeReported_NextOneCanStart()
    {
        A.CallTo(() => _reporter.ReportExecutionStartAsync(A<RtEntityId>._, A<Guid>._, A<PipelineTriggerType>._,
            A<DateTime>._, A<string?>._)).ThrowsAsync(new InvalidOperationException("no controller")).Once();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Context(PipelineRunBusyBehavior.Reject).StartExecutePipelineAsync(Options()));

        await AssertIsFreeAsync();
    }

    [Fact]
    public async Task WhoeverSeesTheEndOfARun_CanStartTheNextOne()
    {
        // Without a gap between the end of a run and the release of its slot.
        _orchestrator.EndsAtOnce = true;
        var context = Context(PipelineRunBusyBehavior.Reject);
        for (var i = 0; i < 500; i++)
        {
            await context.ExecuteAsync(Options());
        }
    }

    [Fact]
    public async Task Redeployed_NewRunDoesNotOverlapWithTheOldOne()
    {
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        await _registry.RemoveAsync(_pipeline);
        _registry.Add(_pipeline);

        var waiting = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        Assert.False(waiting.IsCompleted);

        _orchestrator.Runs.First().End();
        await Soon(waiting);
        await _orchestrator.UntilRunningAsync(2);
        Assert.Equal(1, _orchestrator.MostActiveAtOnce);
    }

    [Fact]
    public async Task GuardedStartDuringADeployment_FindsThePipelineAsSoonAsItIsRegistered()
    {
        await _registry.RemoveAsync(_pipeline);
        var start = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        Assert.False(start.IsCompleted);

        _registry.Add(_pipeline);
        await AdvanceUntilAsync(start);

        await start;
        await _orchestrator.UntilRunningAsync(1);
    }

    [Fact]
    public async Task GuardedStartOfAPipelineThatIsGone_IsAFailedRun()
    {
        await _registry.RemoveAsync(_pipeline);
        var start = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());

        await AdvanceUntilAsync(start);

        await Assert.ThrowsAsync<PipelineExecutionException>(() => start);
        AssertFailedRuns(1, "not found");
        _registry.Add(_pipeline);
        await AssertIsFreeAsync();
    }

    [Fact]
    public async Task KeptStart_SeveralDeploymentsWhileItWaits_KeepsItsPlaceAndRunsOnce()
    {
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var kept = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(KeptOptions());
        using var stopping = new CancellationTokenSource();
        var later = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(CancellableOptions(stopping.Token));

        await RedeployAsync(Trigger(PipelineRunBusyBehavior.Wait));
        await RedeployAsync(Trigger(PipelineRunBusyBehavior.Wait));
        Assert.False(kept.IsCompleted);

        _orchestrator.Runs.First().End();
        await Soon(kept);
        await _orchestrator.UntilRunningAsync(2);
        Assert.False(later.IsCompleted);
        Assert.Equal(1, _orchestrator.MostActiveAtOnce);
        _orchestrator.Runs.Last().End();
        await Soon(later);
        await _orchestrator.UntilRunningAsync(3);
        Assert.Equal(3, _orchestrator.Runs.Count);
        AssertFailedRuns(0);
    }

    [Fact]
    public async Task KeptStart_TriggersNeedLongToStop_KeepsItsPlace()
    {
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var kept = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(KeptOptions());

        _registry.IsUpdating = true;
        await _registry.RemoveAsync(_pipeline);
        await AdvanceAsync(TimeSpan.FromSeconds(40));
        Assert.False(kept.IsCompleted);
        _registry.Add(_pipeline);
        _registry.IsUpdating = false;

        await AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.False(kept.IsCompleted);
        _orchestrator.Runs.First().End();
        await Soon(kept);
        await _orchestrator.UntilRunningAsync(2);
        Assert.Equal(1, _orchestrator.MostActiveAtOnce);
        AssertFailedRuns(0);
    }

    [Fact]
    public async Task KeptStart_TwoPipelinesOfItsGroupAreDeployed_RunsAfterBothAreRegistered()
    {
        var other = NewPipeline();
        _registry.Add(other, Trigger(PipelineRunBusyBehavior.Wait, "group"));
        await Context(PipelineRunBusyBehavior.Wait, "group", pipeline: other).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var kept = Context(PipelineRunBusyBehavior.Wait, "group").StartExecutePipelineAsync(KeptOptions());

        // The stop of the second pipeline waits for its run. The turn of the kept start comes before anything is back.
        _registry.IsUpdating = true;
        await _registry.RemoveAsync(_pipeline);
        await _registry.RemoveAsync(other);
        await AdvanceAsync(TimeSpan.FromSeconds(20));
        _orchestrator.Runs.First().End();
        await AdvanceAsync(TimeSpan.FromSeconds(20));
        Assert.False(kept.IsCompleted);
        Assert.Single(_orchestrator.Runs);

        _registry.Add(other, Trigger(PipelineRunBusyBehavior.Wait, "group"));
        _registry.Add(_pipeline, Trigger(PipelineRunBusyBehavior.Wait, "group"));
        _registry.IsUpdating = false;
        await AdvanceUntilAsync(kept);

        await kept;
        await _orchestrator.UntilRunningAsync(2);
        Assert.Equal(1, _orchestrator.MostActiveAtOnce);
        AssertFailedRuns(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeptStart_UpdateNeverEnds_LongestWaitEndsIt(bool isItsTurn)
    {
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var kept = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(KeptOptions());

        _registry.IsUpdating = true;
        await _registry.RemoveAsync(_pipeline);
        if (isItsTurn)
        {
            _orchestrator.Runs.First().End();
        }

        await AdvanceAsync(TimeSpan.FromSeconds(60));
        Assert.False(kept.IsCompleted);
        _clock.Advance(TimeSpan.FromMinutes(9));

        await AdvanceUntilAsync(kept);
        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => kept);
        Assert.Equal(PipelineRunRefusedException.WaitTimeoutErrorCode, refusal.ErrorCode);
        AssertFailedRuns(1, PipelineRunRefusedException.WaitTimeoutErrorCode);
        Assert.Single(_orchestrator.Runs);
    }

    [Fact]
    public async Task KeptStart_UpdateEndsWithoutItsPipeline_IsRefused()
    {
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        var kept = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(KeptOptions());

        _registry.IsUpdating = true;
        await _registry.RemoveAsync(_pipeline);
        await AdvanceAsync(TimeSpan.FromSeconds(40));
        Assert.False(kept.IsCompleted);
        _registry.IsUpdating = false;
        await AdvanceUntilAsync(kept);

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => kept);
        Assert.Equal(PipelineRunRefusedException.TriggerGoneErrorCode, refusal.ErrorCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TriggerDoesNotCareForItsWaitingStart_DeployedAgain_StartEndsVisibly(bool isAnswered)
    {
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var waiting = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options(isAnswered));

        await RedeployAsync(Trigger(PipelineRunBusyBehavior.Wait));

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Soon(waiting));
        Assert.Equal(PipelineRunRefusedException.WaitCancelledErrorCode, refusal.ErrorCode);
        AssertFailedRuns(isAnswered ? 0 : 1, PipelineRunRefusedException.WaitCancelledErrorCode);
        _orchestrator.Runs.First().End();
        await UntilFreeAsync();
        await _orchestrator.UntilRunningAsync(2);
        Assert.Equal(2, _orchestrator.Runs.Count);
    }

    /// <summary>
    ///     A timer or a stream can fire once more while the other triggers of the old deployment still stop.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldTriggerStartsAfterItsPipelineLeftTheRegistry_DoesNotRunTheNewDefinition(bool isRegisteredAgain)
    {
        var context = await DeployAsync(Trigger(PipelineRunBusyBehavior.Wait));
        _registry.IsUpdating = true;
        await _registry.RemoveAsync(_pipeline);
        if (isRegisteredAgain)
        {
            _registry.Add(_pipeline, new ScheduledTrigger());
        }

        var late = context.StartExecutePipelineAsync(Options());

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Soon(late));
        Assert.Equal(PipelineRunRefusedException.WaitCancelledErrorCode, refusal.ErrorCode);
        AssertFailedRuns(1, PipelineRunRefusedException.WaitCancelledErrorCode);
        Assert.Empty(_orchestrator.Runs);
        _registry.Add(_pipeline);
        _registry.IsUpdating = false;
        await AssertIsFreeAsync();
    }

    /// <summary>
    ///     As before the setting existed: no wait and no refusal, the pipeline is just not there.
    /// </summary>
    [Fact]
    public async Task OldTriggerWithoutTheSetting_StartsAfterItsPipelineLeftTheRegistry_FailsAtOnce()
    {
        var context = await DeployAsync(Trigger(null));
        _registry.IsUpdating = true;
        await _registry.RemoveAsync(_pipeline);

        var error = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            Soon(context.StartExecutePipelineAsync(Options())));

        Assert.IsNotType<PipelineRunRefusedException>(error);
        Assert.Empty(_orchestrator.Runs);
        AssertFailedRuns(0);
    }

    [Fact]
    public async Task KeptStart_NewDefinitionNamesAnotherGroup_WaitsForThatGroup()
    {
        var other = NewPipeline();
        _registry.Add(other);
        await Context(PipelineRunBusyBehavior.Wait, "old", pipeline: other).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var kept = Context(PipelineRunBusyBehavior.Wait, "old").StartExecutePipelineAsync(KeptOptions());
        var third = NewPipeline();
        _registry.Add(third);
        await Context(PipelineRunBusyBehavior.Wait, "new", pipeline: third).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(2);

        await RedeployAsync(Trigger(PipelineRunBusyBehavior.Wait, "new"));
        _orchestrator.Runs.First().End();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(kept.IsCompleted);

        _orchestrator.Runs.Last().End();
        await Soon(kept);
        await _orchestrator.UntilRunningAsync(3);
    }

    [Fact]
    public async Task KeptStart_NewDefinitionHasNoSettingAnyMore_RunsAtOnce()
    {
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        var kept = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(KeptOptions());

        await RedeployAsync(Trigger(null));

        await Soon(kept);
        await _orchestrator.UntilRunningAsync(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeptStart_TriggerIsGone_IsRefusedAndReportedUnlessTheTriggerAnswers(bool isAnswered)
    {
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var kept = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(KeptOptions(isAnswered));

        await RedeployAsync(new ScheduledTrigger());

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Soon(kept));
        Assert.Equal(PipelineRunRefusedException.TriggerGoneErrorCode, refusal.ErrorCode);
        AssertFailedRuns(isAnswered ? 0 : 1, PipelineRunRefusedException.TriggerGoneErrorCode);
        _orchestrator.Runs.First().End();
        await UntilFreeAsync();
        await _orchestrator.UntilRunningAsync(2);
        Assert.Equal(2, _orchestrator.Runs.Count);
    }

    [Fact]
    public async Task KeptStart_PipelineIsRemoved_IsRefused()
    {
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        var kept = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(KeptOptions());

        await _registry.RemoveAsync(_pipeline);
        await AdvanceUntilAsync(kept);

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => kept);
        Assert.Equal(PipelineRunRefusedException.TriggerGoneErrorCode, refusal.ErrorCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("new")]
    public async Task KeptStart_LongestWaitCountsFromTheFirstDeployment(string? newGroup)
    {
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var kept = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(KeptOptions());
        _clock.Advance(TimeSpan.FromMinutes(6));

        await RedeployAsync(Trigger(PipelineRunBusyBehavior.Wait, newGroup));
        // The start takes notice of the new definition on another thread; it must not run into a clock that is ahead.
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(kept.IsCompleted);
        _clock.Advance(TimeSpan.FromMinutes(3));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(kept.IsCompleted);
        _clock.Advance(TimeSpan.FromMinutes(1));

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Soon(kept));
        Assert.Equal(PipelineRunRefusedException.WaitTimeoutErrorCode, refusal.ErrorCode);
        Assert.Single(_orchestrator.Runs);
    }

    [Fact]
    public async Task KeptStart_IsCancelled_LeavesTheLine()
    {
        using var gone = new CancellationTokenSource();
        await Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var options = KeptOptions(true);
        options.StartCancellation = gone.Token;
        var kept = Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(options);

        await gone.CancelAsync();

        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() => Soon(kept));
        Assert.Equal(PipelineRunRefusedException.WaitCancelledErrorCode, refusal.ErrorCode);
        _orchestrator.Runs.First().End();
        await UntilFreeAsync();
    }

    [Fact]
    public async Task DryRun_NeitherWaitsNorKeepsOthersWaiting()
    {
        var context = Context(PipelineRunBusyBehavior.Reject);
        await context.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow) { IsDryRun = true });
        await context.StartExecutePipelineAsync(Options());
        await context.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow) { IsDryRun = true });

        await _orchestrator.UntilRunningAsync(3);
    }

    [Fact]
    public async Task Coalesce_SeveralStartsDuringARun_OneReportedRunAfterIt()
    {
        await Context(null).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        var scheduled = Context(PipelineRunBusyBehavior.Coalesce, scheduled: true);
        for (var i = 0; i < 4; i++)
        {
            await Assert.ThrowsAsync<PipelineRunCoalescedException>(() => scheduled.ExecuteAsync(Options()));
        }

        AssertFailedRuns(0);
        _orchestrator.Runs.First().End();
        await _orchestrator.UntilRunningAsync(2);
        _orchestrator.Runs.Last().End();

        await UntilAsync(() => Fake.GetCalls(_reporter).Any(c =>
            c.Method.Name == nameof(IPipelineExecutionReporter.ReportExecutionEndAsync) &&
            c.GetArgument<PipelineExecutionStatus>(1) == PipelineExecutionStatus.Completed));
        await AssertIsFreeAsync();
        Assert.Equal(3, _orchestrator.Runs.Count);
        Assert.Equal(1, _orchestrator.MostActiveAtOnce);
    }

    [Fact]
    public async Task Coalesce_TriggerIsGoneWhenItsTurnComes_TheNotedRunIsReportedAndNeverExecutes()
    {
        await Context(null).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        await Assert.ThrowsAsync<PipelineRunCoalescedException>(() =>
            Context(PipelineRunBusyBehavior.Coalesce, scheduled: true).ExecuteAsync(ScheduledOptions()));

        await RedeployAsync(Trigger(PipelineRunBusyBehavior.Wait));
        _orchestrator.Runs.First().End();

        await UntilAsync(() => Fake.GetCalls(_reporter).Any(c =>
            c.Method.Name == nameof(IPipelineExecutionReporter.ReportExecutionEndAsync)));
        AssertFailedRuns(1, PipelineRunRefusedException.TriggerGoneErrorCode);
        Assert.Single(_orchestrator.Runs);
        await AssertIsFreeAsync();
    }

    [Fact]
    public async Task Coalesce_NewDefinitionNamesAnotherGroup_TheNotedRunWaitsForThatGroup()
    {
        var other = NewPipeline();
        _registry.Add(other);
        await Context(null).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(1);
        await Context(PipelineRunBusyBehavior.Wait, "new", pipeline: other).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(2);
        await Assert.ThrowsAsync<PipelineRunCoalescedException>(() =>
            Context(PipelineRunBusyBehavior.Coalesce, scheduled: true).ExecuteAsync(ScheduledOptions()));

        await RedeployAsync(Trigger(PipelineRunBusyBehavior.Coalesce, "new", true));
        _orchestrator.Runs.First().End();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(2, _orchestrator.Runs.Count);

        _orchestrator.Runs.Last().End();
        await _orchestrator.UntilRunningAsync(3);
        AssertFailedRuns(0);
    }

    [Fact]
    public async Task Group_KeepsRunsOfAnotherPipelineOfTheTenantFromStarting()
    {
        var other = NewPipeline();
        _registry.Add(other);
        await Context(PipelineRunBusyBehavior.Reject, "billing").StartExecutePipelineAsync(Options());

        await Assert.ThrowsAsync<PipelineRunRefusedException>(() =>
            Context(PipelineRunBusyBehavior.Reject, " Billing", pipeline: other).StartExecutePipelineAsync(Options()));
        await Context(PipelineRunBusyBehavior.Reject, "billing", pipeline: other, tenant: "other")
            .StartExecutePipelineAsync(Options());
    }

    [Fact]
    public async Task CallerWaitsForTheResult_StartThatWouldWaitForTheCaller_IsRefusedAtOnce()
    {
        var called = NewPipeline();
        _registry.Add(called);
        await Context(PipelineRunBusyBehavior.Wait, "billing").StartExecutePipelineAsync(Options());

        var options = Options(true);
        options.CallingPipeline = _pipeline;
        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() =>
            Context(PipelineRunBusyBehavior.Wait, "billing", pipeline: called).StartExecutePipelineAsync(options));

        Assert.Equal(PipelineRunRefusedException.NestedErrorCode, refusal.ErrorCode);
    }

    private ITriggerContext Context(PipelineRunBusyBehavior? whenBusy, string? group = null, bool scheduled = false,
        RtEntityId? pipeline = null, string tenant = Tenant)
    {
        var configuration = Trigger(whenBusy, group, scheduled);
        var nodeContext = A.Fake<INodeContext>();
        A.CallTo(() => nodeContext.GetNodeConfiguration<ITriggerNodeConfiguration>()).Returns(configuration);
        return CreateTriggerContext(_provider, tenant, OctoObjectId.GenerateNewId(), pipeline ?? _pipeline, nodeContext,
            A.Fake<IGlobalConfiguration>());
    }

    private static TriggerNodeConfiguration Trigger(PipelineRunBusyBehavior? whenBusy, string? group = null,
        bool scheduled = false)
    {
        TriggerNodeConfiguration configuration = scheduled ? new ScheduledTrigger() : new EventTrigger();
        configuration.Concurrency = whenBusy == null
            ? null
            : new TriggerConcurrencyConfiguration { WhenBusy = whenBusy, Group = group };
        return configuration;
    }

    /// <summary>
    ///     Registers the pipeline and starts its trigger as a deployment does it.
    /// </summary>
    /// <returns>The context the trigger got</returns>
    private async Task<ITriggerContext> DeployAsync(TriggerNodeConfiguration trigger)
    {
        ITriggerContext? started = null;
        var node = A.Fake<ITriggerPipelineNode>();
        A.CallTo(() => node.StartAsync(A<ITriggerContext>._)).Invokes((ITriggerContext c) => started = c);
        var lookup = A.Fake<INodeLookupService>();
        string? name;
        A.CallTo(() => lookup.TryGetNodeConfigurationQualifiedName(A<Type>._, out name)).Returns(true)
            .AssignsOutAndRefParameters("ContractEvent@1");
        ITriggerPipelineNode? created;
        A.CallTo(() => lookup.TryCreateInstance(A<IServiceProvider>._, A<string>._, out created)).Returns(true)
            .AssignsOutAndRefParameters(node);
        var contexts = A.Fake<IContextCreatorService>();
        A.CallTo(() => contexts.CreateTriggerContext(A<string>._, A<OctoObjectId>._, A<RtEntityId>._, A<INodeContext>._,
                A<IGlobalConfiguration>._))
            .ReturnsLazily((string tenant, OctoObjectId dataFlow, RtEntityId pipeline, INodeContext nodeContext,
                    IGlobalConfiguration global) =>
                CreateTriggerContext(_provider, tenant, dataFlow, pipeline, nodeContext, global));
        await using var provider = new ServiceCollection().AddSingleton(lookup).AddSingleton(contexts)
            .AddSingleton(A.Fake<IPipelineLogger>()).BuildServiceProvider();

        await _registry.Add(_pipeline, trigger).StartTriggerPipelineNodesAsync(provider);
        return started!;
    }

    private async Task RedeployAsync(TriggerNodeConfiguration trigger)
    {
        await _registry.RemoveAsync(_pipeline);
        _registry.Add(_pipeline, trigger);
        // A start that found the registry empty looks again after a pause of the clock.
        await Task.Delay(100, TestContext.Current.CancellationToken);
        _clock.Advance(TimeSpan.FromMilliseconds(100));
    }

    private static ExecutePipelineOptions KeptOptions(bool isAnswered = false)
    {
        return new ExecutePipelineOptions(DateTime.UtcNow)
        {
            RefusalIsAnswered = isAnswered, IsSameTrigger = t => t is EventTrigger
        };
    }

    private static ExecutePipelineOptions ScheduledOptions()
    {
        return new ExecutePipelineOptions(DateTime.UtcNow) { IsSameTrigger = t => t is ScheduledTrigger };
    }

    private static ExecutePipelineOptions Options(bool isAnswered = false)
    {
        return new ExecutePipelineOptions(DateTime.UtcNow) { RefusalIsAnswered = isAnswered };
    }

    private static ExecutePipelineOptions CancellableOptions(CancellationToken cancellationToken)
    {
        return new ExecutePipelineOptions(DateTime.UtcNow) { StartCancellation = cancellationToken };
    }

    private async Task AssertIsFreeAsync()
    {
        var count = _orchestrator.Runs.Count;
        await Context(PipelineRunBusyBehavior.Reject).StartExecutePipelineAsync(Options());
        await _orchestrator.UntilRunningAsync(count + 1);
    }

    /// <summary>
    ///     After the end of a run was signalled, but nobody awaited it.
    /// </summary>
    private async Task UntilFreeAsync()
    {
        await Soon(Context(PipelineRunBusyBehavior.Wait).StartExecutePipelineAsync(Options()));
    }

    private void AssertEndedOnce(Guid run, PipelineExecutionStatus status)
    {
        var ends = Fake.GetCalls(_reporter)
            .Where(c => c.Method.Name == nameof(IPipelineExecutionReporter.ReportExecutionEndAsync))
            .Where(c => c.GetArgument<Guid>(0) == run).Select(c => c.GetArgument<PipelineExecutionStatus>(1));
        Assert.Equal([status], ends);
    }

    private void AssertFailedRuns(int count, string? message = null)
    {
        A.CallTo(() => _reporter.ReportExecutionEndAsync(A<Guid>._, PipelineExecutionStatus.Failed, A<DateTime>._, A<int>._,
                A<string?>.That.Matches(m => message == null || m!.Contains(message)), A<string?>._,
                A<PipelineExecutionFailureKind?>._))
            .MustHaveHappened(count, Times.Exactly);
    }

    /// <summary>
    ///     In small steps, so that the start looks at the registry in between as it does in reality.
    /// </summary>
    private async Task AdvanceAsync(TimeSpan time)
    {
        var step = TimeSpan.FromMilliseconds(500);
        for (var passed = TimeSpan.Zero; passed < time; passed += step)
        {
            _clock.Advance(step);
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private async Task AdvanceUntilAsync(Task task)
    {
        await UntilAsync(() =>
        {
            _clock.Advance(TimeSpan.FromMilliseconds(500));
            return task.IsCompleted;
        });
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
        {
            await Task.Delay(10, limit.Token);
        }
    }

    private static Task Soon(Task task)
    {
        return task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private static RtEntityId NewPipeline()
    {
        return new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
    }

    [NodeName("ContractEvent", 1)]
    private sealed record EventTrigger : TriggerNodeConfiguration;

    [NodeName("ContractSchedule", 1)]
    [NodeRunStartKind(PipelineRunStartKind.Scheduled)]
    private sealed record ScheduledTrigger : TriggerNodeConfiguration;

    private sealed class Registry
    {
        private readonly ConcurrentDictionary<RtEntityId, PipelineRegistration> _registrations = new();

        public Registry()
        {
            Service = A.Fake<IPipelineRegistryService>();
            PipelineRegistration? ignored;
            A.CallTo(() => Service.TryGetPipelineRegistration(A<string>._, A<RtEntityId>._, out ignored!))
                .ReturnsLazily((string _, RtEntityId id, PipelineRegistration? _) => _registrations.ContainsKey(id))
                .AssignsOutAndRefParametersLazily((string _, RtEntityId id, PipelineRegistration? _) =>
                    [_registrations.GetValueOrDefault(id)]);
            A.CallTo(() => Service.IsUpdating).ReturnsLazily(() => IsUpdating);
        }

        public IPipelineRegistryService Service { get; }

        /// <summary>
        ///     Whether a deployment is still going on.
        /// </summary>
        public bool IsUpdating { get; set; }

        public PipelineRegistration Add(RtEntityId pipeline, TriggerNodeConfiguration? trigger = null)
        {
            return _registrations[pipeline] = new PipelineRegistration(Tenant, OctoObjectId.GenerateNewId(), pipeline, false,
                new NodeDefinitionRoot
                {
                    Triggers = [trigger ?? Trigger(PipelineRunBusyBehavior.Wait)],
                    Transformations = new List<NodeConfiguration>()
                }, A.Fake<IGlobalConfiguration>(), new Dictionary<string, object?>());
        }

        /// <summary>
        ///     As a deployment does it: out of the registry first, then the triggers stop.
        /// </summary>
        public async Task RemoveAsync(RtEntityId pipeline)
        {
            if (_registrations.TryRemove(pipeline, out var registration))
            {
                await registration.StopTriggerPipelineNodesAsync();
            }
        }

        public void Remove(RtEntityId pipeline)
        {
            _registrations.TryRemove(pipeline, out _);
        }
    }

    private sealed class ControlledOrchestrator : IEtlDataOrchestrator
    {
        private readonly Lock _sync = new();
        private int _active;

        public ConcurrentQueue<ControlledRun> Runs { get; } = new();
        public int MostActiveAtOnce { get; private set; }
        public bool EndsAtOnce { get; set; }

        public async Task<object?> ExecutePipelineAsync<TEtlContext>(NodeDefinitionRoot nodeDefinitionRoot,
            TEtlContext etlContext, IPipelineDebugger? pipelineDebugger = null, object? value = null,
            IPipelineExecutionMode? executionMode = null) where TEtlContext : class, IEtlContext
        {
            if (EndsAtOnce)
            {
                return null;
            }

            var run = new ControlledRun();
            lock (_sync)
            {
                MostActiveAtOnce = Math.Max(MostActiveAtOnce, ++_active);
            }

            Runs.Enqueue(run);
            try
            {
                return await run.Completion;
            }
            finally
            {
                lock (_sync)
                {
                    _active--;
                }
            }
        }

        public Task UntilRunningAsync(int count)
        {
            return UntilAsync(() => Runs.Count >= count);
        }
    }

    private sealed class ControlledRun
    {
        private readonly TaskCompletionSource<object?> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<object?> Completion => _end.Task;

        public void End(object? result = null) => _end.SetResult(result);

        public void Fail(Exception exception) => _end.SetException(exception);
    }
}

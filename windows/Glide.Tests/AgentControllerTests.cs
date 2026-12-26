using Glide.Core;
using static Glide.Tests.Events;

namespace Glide.Tests;

public sealed class AgentControllerTests : AgentLoopTest
{
    private const string Continue = "Continue the task. Reply with commands only.";
    private void SaysUser(int message, string text) => Check.True(session.Text(message).EndsWith($"<user>{text}</user>"), session.Text(message));
    private void Has(int message, string part) => Check.Contains(part, session.Text(message));
    private void Lacks(int message, string part) => Check.NotContains(part, session.Text(message));
    private void Enqueued(params GlideAction[] actions) => Check.Seq(actions, executor.Enqueued);
    private void Calls(params bool[] calls) => Check.Seq(calls, perception.Calls);
    private static GlideAction Confirm(string q) => new GlideAction.Confirm(q);

    private void ShortDoneCheck(int timeout = 40)
    {
        controller.DoneCheckTimeout = Ms(timeout);
        controller.DoneCheckInterval = Ms(10);
    }

    // ---- The loop

    [Test] public async Task TaskSendsObservationAndInstruction()
    {
        var changes = new List<AgentPhase>();
        controller.OnPhaseChange = changes.Add;
        Check.False(session.IsRunning);
        controller.Submit("  open safari \n");
        Check.Equal(AgentPhase.Starting, controller.Phase);
        Check.Seq(["open safari"], ui.Tasks);
        await Sent(1);
        Has(0, "<screen");
        SaysUser(0, "open safari");
        Check.Null(session.Sent[0].Image);
        Calls(false);
        Check.Equal(AgentPhase.Thinking, controller.Phase);
        Check.True(ReferenceEquals(executor.Delegate, controller));
        Check.Seq([AgentPhase.Starting, AgentPhase.Thinking], ui.Phases);
        Check.Seq(ui.Phases, changes);
    }

    [Test] public async Task UnchangedScreenIsReportedAndRepeatingLoopsStop()
    {
        perception.FixedWindowTitle = "Same";
        await StartTask();
        session.Reply("click #3\n");
        await Sent(2);
        Has(1, "the screen looks the same as before your last commands");
        Lacks(1, "you repeated the same commands");
        session.Reply("click #3\n");
        await Sent(3);
        Has(2, "you repeated the same commands and nothing changed");
        session.Reply("click #3\n");
        await Idle();
        Check.Equal(3, session.Sent.Count);
        Check.Equal("I stopped: the same steps kept repeating without changing anything.", ui.Said[^1]);
    }

    [Test] public async Task AChangingScreenGetsNoProgressNote()
    {
        await StartTask();
        session.Reply("click #3\n");
        await Sent(2);
        Lacks(1, "looks the same");
    }

    [Test] public async Task InstantCommandRunsWithoutTheModel()
    {
        settings = settings with { InstantCommands = true };
        controller.Submit("open Safari", InputSource.Voice);
        await Until(() => controller.Phase == AgentPhase.Idle && executor.Performed.Count == 1);
        Check.Seq([new GlideAction.Open("Safari")], executor.Performed);
        Check.Equal(0, session.Sent.Count);
        Check.Seq(["open Safari"], ui.Tasks);
    }

    [Test] public async Task FailedInstantCommandFallsBackToTheModel()
    {
        settings = settings with { InstantCommands = true };
        executor.FailNext = "no app named Safarri";
        controller.Submit("open Safarri", InputSource.Voice);
        await Sent(1);
        Has(0, "no app named Safarri");
        SaysUser(0, "open Safarri");
    }

    [Test] public async Task ToolCallPlaceholderGetsAFormatReminder()
    {
        await StartTask();
        session.Reply("#tool-call read: no tools exist here; write Glide commands as plain lines\n");
        await Sent(2);
        Has(1, "could not run '#tool-call read");
        Check.Equal(0, ui.Said.Count);
    }

    [Test] public async Task EmptyInstructionIsIgnored()
    {
        controller.Submit("   ", InputSource.Voice);
        await Pause();
        Check.Equal(0, session.Sent.Count);
        Check.Equal(AgentPhase.Idle, controller.Phase);
    }

    [Test] public async Task CommandsRunWhileStreamingThenContinuationThenDone()
    {
        await StartTask();
        session.Push(Start, Delta("click #3\nlo"));
        Enqueued(Click(3));
        Check.Equal(AgentPhase.Acting, controller.Phase);
        session.Push(Delta("ok\n"));
        Enqueued(Click(3));
        session.Push(Stop, new ModelEvent.Assistant("click #3\nlook\n", false));
        Enqueued(Click(3));
        executor.PendingFeedback = ["clicked #3 \"Safari\""];
        session.Push(Result(Ok));

        await Sent(2);
        Has(1, "<screen");
        Has(1, "Window 2");
        Has(1, "- clicked #3 'Safari'");
        Check.True(session.Text(1).EndsWith(Continue));
        Check.Equal(AgentPhase.Thinking, controller.Phase);
        Check.Seq([Click(3)], executor.Performed);
        Check.Equal(1, ui.Metrics.Count);
        var m = Check.NotNull(controller.LastMetrics);
        Check.True(m is { FirstTokenMs: not null, FirstActionMs: not null, TurnMs: not null, PerceptionMs: not null });

        session.Reply("done");
        await Idle();
        Check.Equal(2, session.Sent.Count);
        Check.Null(ui.Activities[^1]);
        Check.Equal(0, ui.Errors.Count);
    }

    [Test] public async Task FallbackToAssistantMessageWithoutPartialMessages()
    {
        await StartTask();
        session.Push(new ModelEvent.Assistant("click #1\ndone", false));
        Enqueued(Click(1));
        session.Push(Result(Ok));
        await Idle();
        Enqueued(Click(1));
        Check.Equal(1, session.Sent.Count);
    }

    [Test] public async Task FinalLineWithoutNewlineIsFlushedAtMessageStop()
    {
        await StartTask();
        session.Push(Start, Delta("click #1\nclick #2"));
        Enqueued(Click(1));
        session.Push(Stop);
        Enqueued(Click(1), Click(2));
        session.Push(Result(Ok));
        await Sent(2);
    }

    [Test] public async Task LineCutOffByTheOutputLimitDoesNotRun()
    {
        await StartTask();
        session.Push(Start, Delta("click #1\nclick #1"));
        Enqueued(Click(1));
        session.Push(new ModelEvent.Assistant("click #1\nclick #1", false),
            Result(new TurnResult { Subtype = "success", Text = "click #1\nclick #1", TerminalReason = TurnResult.OutputLimitReason }));
        Enqueued(Click(1));
        await Sent(2);
        Has(1, "cut off at the output limit");
        Has(1, "'click #1' was not run");
    }

    [Test] public async Task PartialLineOfAFailedTurnDoesNotRun()
    {
        await StartTask();
        session.Push(Start, Delta("type \"hello wor"));
        session.Push(Result(new TurnResult { IsError = true, Subtype = "error", Text = "The connection to MiniMax was lost. Try again.", TerminalReason = TurnResult.ModelApiErrorReason }));
        Enqueued();
        Check.Seq(["The connection to MiniMax was lost. Try again."], ui.Errors);
    }

    [Test] public async Task ApiModelErrorsAreShownAsIs()
    {
        await StartTask();
        const string message = "Groq rejected the request (400). Details: Please reduce the length of the messages: requested 140123 tokens; authorization header ok";
        session.Push(new ModelEvent.Assistant(message, true),
            Result(new TurnResult { IsError = true, Subtype = "error", Text = message, TerminalReason = TurnResult.ModelApiErrorReason }));
        Check.Seq([message], ui.Errors);
    }

    [Test] public async Task ProseOnlyReplyEndsTheTask()
    {
        await StartTask("where is the wifi menu?");
        const string prose = "The Wi-Fi menu is at the bottom right of the screen.";
        session.Reply(prose);
        await Idle();
        Enqueued(new GlideAction.Say(prose));
        Check.Seq([prose], ui.Said);
        Check.Equal(1, session.Sent.Count);
    }

    [Test] public async Task SayAndAnnotationsOnlyEndTheTask()
    {
        await StartTask("where is send?");
        session.Reply("circle #4 \"Send\"\nsay \"It's here.\"\n");
        await Idle();
        Check.Equal(2, executor.Enqueued.Count);
        Check.Equal(1, session.Sent.Count);
    }

    [Test] public async Task InvalidOnlyReplyTriggersExactlyOneFormatReminder()
    {
        await StartTask();
        session.Reply("click nowhere\n");
        await Sent(2);
        Has(1, "Your last reply could not be run");
        Has(1, "could not run 'click nowhere'");
        Has(1, "<screen");
        session.Reply("click nowhere\n");
        await Idle();
        await Pause();
        Check.Equal(2, session.Sent.Count);
        Check.Equal("I couldn't turn the model's reply into commands, so I stopped.", ui.Said[^1]);
    }

    [Test] public async Task InvalidLinesAlongsideActionsGoToFeedback()
    {
        await StartTask();
        session.Reply("click #2\nkey cmd+bogus\n");
        await Sent(2);
        Has(1, "could not run 'key cmd+bogus'");
        Has(1, "Continue the task");
    }

    [Test] public async Task MaxStepsPausesTheTask()
    {
        settings = settings with { MaxStepsPerTask = 2 };
        await StartTask();
        session.Reply("click #1\n");
        await Sent(2);
        session.Reply("click #1\n");
        await Sent(3);
        session.Reply("click #1\n");
        await Idle();
        await Pause();
        Check.Equal(3, session.Sent.Count);
        Check.Equal("I paused after 2 steps. Say \"keep going\" to continue.", ui.Said[^1]);
        controller.Submit("keep going", InputSource.Voice);
        await Sent(4);
        SaysUser(3, "keep going");
        Check.Equal(0, session.Restarts);
    }

    [Test] public async Task SettleDelayAfterUiActions()
    {
        settings = settings with { SettleDelayMs = 150 };
        await StartTask();
        session.Reply("click #1\n");
        await Pause(40);
        Check.Equal(1, session.Sent.Count);
        await Sent(2);
    }

    // ---- Settling after a batch

    /// The screen changes on the nth look; room so a slow machine still sees it before the cap.
    private void ChangesOnCall(int call)
    {
        controller.SettleCap = Ms(1000);
        perception.WindowTitleForCall = n => n >= call ? "Sheet" : "Compose";
    }

    [Test] public async Task ASlowScreenIsLookedAtAgainInsteadOfCalledUnchanged()
    {
        ChangesOnCall(3);
        await StartTask();
        session.Reply("click #3\n");
        await Sent(2);
        Lacks(1, "looks the same");
        Has(1, "Sheet");
        Check.Equal(4, perception.Calls.Count);
    }

    [Test] public async Task AnUnchangedScreenIsReportedOnlyAfterLookingAgain()
    {
        perception.FixedWindowTitle = "Same";
        await StartTask();
        session.Reply("click #3\n");
        await Sent(2);
        Has(1, "the screen looks the same as before your last commands");
        Check.True(perception.Calls.Count >= 3);
    }

    [Test] public async Task TheReportedTurnCarriesTheSettleTime()
    {
        ChangesOnCall(3);
        await StartTask();
        session.Reply("click #3\n");
        await Sent(2);
        session.Reply("done");
        await Idle();
        Check.Equal(2, ui.Metrics.Count);
        Check.True(ui.Metrics[0].SettleMs is null);
        Check.True(ui.Metrics[1].SettleMs is not null);
    }

    [Test] public async Task AChangedFirstLookIsSentWithoutLookingAgain()
    {
        await StartTask();
        session.Reply("click #3\n");
        await Sent(2);
        Calls(false, false);
        session.Reply("done");
        await Idle();
        Check.True(ui.Metrics[^1].SettleMs is null);
    }

    [Test] public async Task BatchesThatWouldNotShowAreNotLookedAtAgain()
    {
        perception.FixedWindowTitle = "Same";
        await StartTask();
        session.Reply("look\n");
        await Sent(2);
        Check.Equal(2, perception.Calls.Count);
        session.Reply("hover #3\nkey ctrl+c\n");
        await Sent(3);
        Check.Equal(3, perception.Calls.Count);
        executor.FailNext = "#3 is covered";
        session.Reply("click #3\n");
        await Sent(4);
        Check.Equal(4, perception.Calls.Count);
    }

    [Test] public async Task LookingAgainKeepsTheScreenshotPolicy()
    {
        settings = settings with { ScreenshotPolicy = ScreenshotPolicy.Always };
        perception.SinglePassScreenshotIf = true;
        ChangesOnCall(4);
        await StartTask();
        session.Reply("click #3\n");
        await Sent(2);
        Calls(true, true, true, true, true);
        Check.True(session.Sent[1].Image is not null);
        Has(1, "Sheet");
    }

    [Test] public async Task ASparseScreenIsNotLookedAtAgain()
    {
        perception.ElementCount = 3;
        perception.FixedWindowTitle = "Game";
        await StartTask();
        session.Reply("click #3\n");
        await Sent(2);
        Calls(false, true, false, true);
        Check.True(session.Sent[1].Image is not null);
    }

    [Test] public async Task APointClickIsNotLookedAtAgain()
    {
        perception.FixedWindowTitle = "Canvas";
        await StartTask();
        session.Reply("click 400,300\n");
        await Sent(2);
        Check.Equal(2, perception.Calls.Count);
    }

    [Test] public async Task AStopCancelsTheLookInFlight()
    {
        await StartTask();
        perception.HoldNext = true;
        session.Reply("click #3\n");
        await Until(() => perception.IsHolding);
        controller.Stop();
        perception.Release();
        await Until(() => perception.CancelledCalls == 1);
        await Pause();
        Check.Equal(1, session.Sent.Count);
    }

    [Test] public async Task WithoutScreenRecordingTheSettledScreenIsNotReadAgain()
    {
        settings = settings with { ScreenshotPolicy = ScreenshotPolicy.Always };
        perception.ScreenRecordingAvailable = false;
        ChangesOnCall(3);
        await StartTask();
        session.Reply("click #3\n");
        await Sent(2);
        Has(1, "Sheet");
        Calls(true, true, false, false);
    }

    [Test] public async Task ASteerWhileLookingAgainDropsTheOldContinuation()
    {
        controller.SettleRechecks = [Ms(150)];
        controller.SettleCap = Ms(1000);
        perception.FixedWindowTitle = "Same";
        await StartTask();
        session.Reply("click #3\n");
        await Until(() => perception.Calls.Count == 2);
        controller.Submit("open notes instead");
        await Sent(2);
        SaysUser(1, "open notes instead");
        await Pause(250);
        Check.Equal(2, session.Sent.Count);
        Check.Equal(3, perception.Calls.Count);
    }

    [Test] public async Task AStopWhileLookingAgainSendsNothing()
    {
        controller.SettleRechecks = [Ms(100)];
        controller.SettleCap = Ms(1000);
        perception.FixedWindowTitle = "Same";
        await StartTask();
        session.Reply("click #3\n");
        await Until(() => perception.Calls.Count == 2);
        controller.Stop();
        await Pause(200);
        Check.Equal(1, session.Sent.Count);
        Check.Equal(2, perception.Calls.Count);
    }

    // ---- Steering and stopping

    [Test] public async Task SteeringMidTurn()
    {
        await StartTask();
        session.Push(Start, Delta("click #1\n"));
        Enqueued(Click(1));
        int cancels = executor.CancelCount;
        controller.Submit("actually open notes", InputSource.Voice);
        Check.Equal(1, session.Interrupts);
        Check.True(executor.CancelCount > cancels);
        Check.Equal(AgentPhase.Thinking, controller.Phase);
        Check.Seq(["open safari"], ui.Tasks);
        session.Push(Delta("click #2\n"), Stop);
        Enqueued(Click(1));
        await Pause();
        Check.Equal(1, session.Sent.Count);
        session.Push(WasInterrupted);
        await Sent(2);
        Has(1, "New instruction while you were working");
        SaysUser(1, "actually open notes");
        Has(1, "<screen");
        Check.Equal(0, ui.Errors.Count);
        session.Reply("click #5\ndone");
        await Idle();
        Enqueued(Click(1), Click(5));
    }

    [Test] public async Task TwoSteersBeforeTheResultAreCombined()
    {
        await StartTask("a");
        session.Push(Start, Delta("click #1\n"));
        controller.Submit("b");
        controller.Submit("c");
        Check.Equal(1, session.Interrupts);
        session.Push(WasInterrupted);
        await Sent(2);
        SaysUser(1, "b; c");
    }

    [Test] public async Task SteerTimeoutSendsWithoutResult()
    {
        controller.SteerResultTimeout = Ms(80);
        await StartTask("a");
        session.Push(Start);
        controller.Submit("b");
        await Pause(20);
        Check.Equal(1, session.Sent.Count);
        await Sent(2);
        SaysUser(1, "b");
        session.Push(Delta("click #9\n"), WasInterrupted);
        Enqueued();
        session.Reply("click #4\ndone");
        await Idle();
        Enqueued(Click(4));
    }

    [Test] public async Task SteerBetweenTurnsAbandonsContinuationAndSendsNow()
    {
        await StartTask("a");
        perception.HoldNext = true;
        session.Reply("click #1\n");
        await Until(() => perception.IsHolding);
        controller.Submit("b");
        Check.Equal(0, session.Interrupts);
        await Sent(2);
        perception.Release();
        await Pause();
        Check.Equal(2, session.Sent.Count);
        Has(1, "New instruction while you were working");
        SaysUser(1, "b");
    }

    [Test] public async Task SteerBeforeFirstMessageFoldsIntoTask()
    {
        perception.HoldNext = true;
        controller.Submit("open safari");
        await Until(() => perception.IsHolding);
        controller.Submit("no, chrome");
        await Sent(1);
        perception.Release();
        await Pause();
        Check.Equal(1, session.Sent.Count);
        SaysUser(0, "open safari; no, chrome");
    }

    [Test] public async Task StopIgnoresTheRestOfTheTurn()
    {
        await StartTask();
        session.Push(Start, Delta("click #1\n"));
        controller.Stop();
        Check.Equal(1, session.Interrupts);
        Check.Equal(AgentPhase.Idle, controller.Phase);
        Check.Null(ui.Activities[^1]);
        session.Push(Delta("click #2\n"), Stop, WasInterrupted);
        await Pause();
        Enqueued(Click(1));
        Check.Equal(1, session.Sent.Count);
        Check.Equal(0, ui.Errors.Count);
        controller.Submit("next");
        await Sent(2);
        session.Reply("click #3\ndone");
        await Idle();
        Enqueued(Click(1), Click(3));
    }

    [Test] public async Task NewTaskBeforeInterruptedResultArrives()
    {
        await StartTask("a");
        session.Push(Start, Delta("click #1\n"));
        controller.Stop();
        controller.Submit("b");
        await Sent(2);
        session.Push(Delta("click #9\n"), WasInterrupted);
        Enqueued(Click(1));
        session.Reply("click #4\ndone");
        await Idle();
        Enqueued(Click(1), Click(4));
    }

    [Test] public void StopWhileIdleDoesNotInterrupt()
    {
        controller.Stop();
        Check.Equal(0, session.Interrupts);
        Check.Equal(AgentPhase.Idle, controller.Phase);
    }

    // ---- Confirmation

    [Test] public async Task ConfirmDeclinedStopsTheTask()
    {
        ui.ConfirmAnswer = false;
        await StartTask("email sam");
        session.Reply("confirm \"Send the email to Sam?\"\nclick #9\n");
        await Idle();
        Check.Seq(["Send the email to Sam?"], ui.Questions);
        Check.Equal("Okay, I stopped there.", ui.Said[^1]);
        Check.False(executor.Performed.Contains(Click(9)));
        await Pause();
        Check.Equal(1, session.Sent.Count);
        Check.True(ui.Phases.Contains(AgentPhase.Confirming));
    }

    [Test] public async Task ConfirmDeclinedWhileStreamingIgnoresLaterCommands()
    {
        ui.ConfirmAnswer = false;
        await StartTask("email sam");
        session.Push(Start, Delta("confirm \"Send?\"\n"));
        await executor.Drain(); // As a real executor would while the model is still writing.
        Check.Equal(AgentPhase.Idle, controller.Phase);
        Check.Equal(1, session.Interrupts);
        session.Push(Delta("click #9\n"), WasInterrupted);
        Check.False(executor.Enqueued.Contains(Click(9)));
        Check.Equal(0, ui.Errors.Count);
    }

    /// Found on a real desktop: a command declined at its own question was still queued, and ran.
    [Test] public async Task DeclinedRiskyCommandIsNeverEnqueued()
    {
        ui.ConfirmAnswer = false;
        executor.AskAtOnce = true;
        controller.Submit("clean up my files please now");
        await Sent(1);
        session.Push(new ModelEvent.TextDelta("type \"Remove-Item -Recurse C:\\\\stuff\\n\"\ndone\n"));
        await Check.Eventually(() => controller.Phase == AgentPhase.Idle);
        Check.False(executor.Enqueued.Any(a => a is GlideAction.TypeText), string.Join(" | ", executor.Enqueued));
    }

    [Test] public async Task ConfirmApprovedContinues()
    {
        await StartTask("email sam");
        session.Reply("confirm \"Send?\"\nclick #9\n");
        await Sent(2);
        Check.True(executor.Performed.Contains(Click(9)));
        Check.Equal(AgentPhase.Thinking, controller.Phase);
    }

    private const string ClickSend = "Click “Send” in TestApp?", ClickDeleteAccount = "Click “Delete account” in TestApp?";

    [Test] public async Task RiskyClickWithoutConfirmAsksFirst()
    {
        perception.Labels = new() { [9] = "Send" };
        ui.ConfirmAnswer = false;
        await StartTask("email sam");
        session.Reply("click #9\n");
        await Idle();
        Enqueued(Confirm(ClickSend), Click(9));
        Check.Seq([ClickSend], ui.Questions);
        Check.False(executor.Performed.Contains(Click(9)));
        Check.Equal("Okay, I stopped there.", ui.Said[^1]);
    }

    [Test] public async Task ModelsOwnConfirmIsNotAskedTwice()
    {
        perception.Labels = new() { [9] = "Send" };
        await StartTask("email sam");
        session.Reply("confirm \"Send the email to Sam?\"\nsay \"Sending\"\nclick #9\nclick #9\n");
        await Sent(2);
        Check.Seq(["Send the email to Sam?", ClickSend], ui.Questions);
        Check.Equal(2, executor.Performed.Count(a => a.Equals(Click(9))));
    }

    [Test] public async Task ConfirmThatNamesSomethingElseDoesNotWaiveTheGate()
    {
        perception.Labels = new() { [14] = "Delete account" };
        await StartTask("open settings");
        session.Reply("confirm \"Open settings?\"\nclick #14\n");
        await Sent(2);
        Check.Seq(["Open settings?", ClickDeleteAccount], ui.Questions);
    }

    [Test] public async Task DecliningTheGateAfterAMismatchedConfirmKeepsTheClickFromRunning()
    {
        perception.Labels = new() { [14] = "Delete account" };
        ui.ConfirmAnswer = false;
        await StartTask("open settings");
        session.Reply("confirm \"Open settings?\"\nclick #14\n");
        await Idle();
        Enqueued(Confirm("Open settings?"), Confirm(ClickDeleteAccount), Click(14));
        Check.False(executor.Performed.Contains(Click(14)));
    }

    [Test] public async Task AnOpenBetweenConfirmAndClickStillAsks()
    {
        perception.Labels = new() { [9] = "Send" };
        await StartTask("email sam");
        session.Reply("confirm \"Send it?\"\nopen \"Mail\"\nclick #9\n");
        await Sent(2);
        Check.Seq(["Send it?", ClickSend], ui.Questions);
    }

    // ---- Failing fast

    [Test] public async Task AFailureDropsTheRestOfTheBatchAndItsDone()
    {
        executor.FailNext = "#1 is covered by Dialog; look again";
        await StartTask();
        session.Reply("click #1\ntype \"x\"\nkey return\ndone");
        await Sent(2);
        Check.Equal(0, executor.Performed.Count);
        Check.True(controller.Phase != AgentPhase.Idle);
        Has(1, "#1 is covered by Dialog");
        Has(1, "skipped 2 later command(s) because “Click #1” failed; don't repeat a step that may have worked. Skipped: Type “x”; Press Enter");
        Has(1, "your done was not accepted");
        session.Reply("click #2\ndone");
        await Idle();
        Check.Seq([Click(2)], executor.Performed);
    }

    [Test] public async Task CommandsStreamedAfterAFailureGetNoGateQuestion()
    {
        perception.Labels = new() { [9] = "Send" };
        executor.FailNext = "#1 is no longer on screen; look again";
        await StartTask("email sam");
        session.Push(Start, Delta("click #1\n"));
        await executor.Drain(); // The click fails while the model is still writing.
        session.Push(Delta("click #9\ndone"), Stop, Result(Ok));
        await Sent(2);
        Check.False(executor.Enqueued.Contains(Confirm(ClickSend)));
        Check.False(executor.Performed.Contains(Click(9)));
        Check.Equal(0, ui.Questions.Count);
        Has(1, "skipped 1 later command(s)");
    }

    [Test] public async Task AMadeUpIdStopsTheBatchBeforeItRuns()
    {
        await StartTask();
        session.Reply("click #99\ntype \"x\"\ndone");
        await Sent(2);
        Enqueued();
        Has(1, "no #99 in the latest screen");
        Has(1, "1 later line(s) were not run");
        Has(1, "your done was not accepted");
    }

    [Test] public async Task AMadeUpIdAloneIsNotAFormatProblem()
    {
        await StartTask();
        session.Reply("click #99\n");
        await Sent(2);
        Check.True(session.Text(1).EndsWith(Continue), session.Text(1));
    }

    /// Three turns whose first command fails, on a screen that doesn't change: the task stops.
    private async Task FailThreeTurns(string reply, Func<int, string> error)
    {
        perception.FixedWindowTitle = "Same";
        await StartTask();
        for (int turn = 1; turn <= 3; turn++)
        {
            executor.FailNext = error(turn);
            session.Reply(reply);
            if (turn < 3) await Sent(turn + 1);
        }
        await Idle();
    }

    [Test] public async Task AnInstantCommandAfterATaskThatEndedOnAFailureRuns()
    {
        await FailThreeTurns("click #1\ntype \"x\"\n", t => $"failure {t}");
        settings = settings with { InstantCommands = true };
        controller.Submit("scroll down", InputSource.Voice);
        await Until(() => controller.Phase == AgentPhase.Idle && executor.Performed.Contains(new GlideAction.Scroll(null, 0, 5)));
    }

    [Test] public async Task ADisabledTargetIsNotRefusedWhileStreaming()
    {
        perception.Disabled = [7];
        await StartTask();
        session.Reply("set #5 \"hi\"\nclick #7\n");
        await Sent(2);
        Enqueued(new GlideAction.SetText(new Target.Element(5), "hi"), Click(7));
    }

    [Test] public async Task AnUnterminatedTypeStopsTheBatch()
    {
        await StartTask("message sam");
        session.Reply("type \"Hi Sam,\nkey enter\ndone");
        await Sent(2);
        Enqueued();
        Has(1, "unterminated quote: nothing was typed");
        Has(1, "1 later line(s) were not run");
    }

    [Test] public async Task AnInvalidLineAfterCommandsStopsTheBatch()
    {
        await StartTask();
        session.Reply("click #2\nkey cmd+bogus\nclick #3\ndone");
        await Sent(2);
        Enqueued(Click(2));
        Has(1, "could not run 'key cmd+bogus'");
    }

    [Test] public async Task FailuresInThreeTurnsInARowEndTheTask()
    {
        perception.FixedWindowTitle = "Same";
        await StartTask();
        for (int turn = 1; turn <= 2; turn++)
        {
            executor.FailNext = $"failure {turn}";
            session.Reply("click #1\n");
            await Sent(turn + 1);
        }
        session.Reply("click #2\n"); // A turn that works resets the count.
        await Sent(4);
        for (int turn = 1; turn <= 2; turn++)
        {
            executor.FailNext = $"again {turn}";
            session.Reply("click #1\n");
            await Sent(4 + turn);
        }
        executor.FailNext = "#1 is covered";
        session.Reply("click #1\n");
        await Idle();
        Check.Equal(6, session.Sent.Count);
        Check.Equal("I stopped: commands kept failing. The last one, “Click #1”, failed: #1 is covered", ui.Said[^1]);
    }

    [Test] public async Task DifferentFailuresThatChangeTheScreenDontEndTheTask()
    {
        await StartTask();
        for (int turn = 1; turn <= 4; turn++)
        {
            executor.FailNext = $"failure {turn}";
            session.Reply($"set #{turn} \"x\"\n");
            await Sent(turn + 1);
        }
        Check.True(controller.Phase != AgentPhase.Idle);
        Check.False(ui.Said.Any(s => s.StartsWith("I stopped")));
    }

    [Test] public async Task TheSameFailureRepeatedEndsTheTaskEvenIfTheScreenChanges()
    {
        await StartTask();
        for (int turn = 1; turn <= 3; turn++)
        {
            executor.FailNext = "#1 is covered";
            session.Reply("click #1\n");
            await Sent(turn + 1);
        }
        executor.FailNext = "#1 is covered";
        session.Reply("click #1\n");
        await Idle();
        Check.Equal(4, session.Sent.Count);
        Check.Equal("I stopped: commands kept failing. The last one, “Click #1”, failed: #1 is covered", ui.Said[^1]);
    }

    [Test] public async Task AStoppedTaskLeavesNoFeedbackForTheNextOne()
    {
        await FailThreeTurns("click #5\ntype \"x\"\n", _ => "#5 is disabled");
        controller.Submit("write an email to Bob");
        await Sent(4);
        Lacks(3, "#5 is disabled");
        Lacks(3, "skipped");
    }

    [Test] public async Task StopDropsTheBatchFeedback()
    {
        await StartTask();
        session.Reply("click #1\n");
        await Sent(2);
        executor.PendingFeedback = ["User declined: Click “Send” in TestApp?"];
        controller.Stop();
        controller.Submit("open notes");
        await Sent(3);
        Lacks(2, "User declined");
    }

    [Test] public async Task TheStepLimitPauseKeepsTheFeedbackForKeepGoing()
    {
        settings = settings with { MaxStepsPerTask = 0 };
        await StartTask();
        executor.FailNext = "#1 is covered";
        session.Reply("click #1\n");
        await Idle();
        controller.Submit("keep going", InputSource.Voice);
        await Sent(2);
        Has(1, "#1 is covered");
    }

    [Test] public async Task ADoneAfterAFormatReminderComparesWithTheReminderScreen()
    {
        ShortDoneCheck();
        perception.WindowTitleForCall = n => n == 1 ? "A" : n == 2 ? "B" : "C";
        await StartTask();
        session.Reply("click #3\n");
        await Sent(2);
        session.Reply("key cmd+bogus\n");
        await Sent(3);
        session.Reply("click #7\ndone");
        await Sent(4);
        Has(3, "the screen didn't change after “Click #7”");
    }

    [Test] public async Task AFailedDrawingDoesNotBlockDone()
    {
        await StartTask("where is send?");
        var circle = new GlideAction.Annotate(new Annotation { Kind = AnnotationKind.Circle, Target = new Target.Element(4) });
        session.Push(Start, Delta("circle #4\n"));
        controller.ExecutorDidFail(circle, "#4 is no longer on screen");
        session.Push(Delta("done"), Stop, Result(Ok));
        await Idle();
        Check.Equal(1, session.Sent.Count);
    }

    // ---- Checking done

    [Test] public async Task AnOpenFollowedByAClickMayLeaveAnotherAppInFront()
    {
        await StartTask("join my next meeting");
        session.Reply("open \"Calendar\"\nclick #14\ndone");
        await Idle();
        Check.Equal(1, session.Sent.Count);
    }

    [Test] public async Task AnOpenedAppIsRecognizedByPidWhateverItsName()
    {
        ShortDoneCheck();
        perception.AppName = "Nachrichten";
        perception.Pid = 42;
        executor.OpenedAppPid = 42;
        await StartTask("open messages");
        session.Reply("open \"Messages\"\ndone");
        await Idle();
        Check.Equal(1, session.Sent.Count);
        executor.OpenedAppPid = 7;
        controller.Submit("open messages again");
        await Sent(2);
        session.Reply("open \"Messages\"\ndone");
        await Sent(3);
        Has(2, "“Messages” is not in front (Nachrichten is)");
    }

    [Test] public async Task DoneAfterAnUnchangedScreenIsRefusedOnce()
    {
        ShortDoneCheck(60);
        perception.FixedWindowTitle = "Compose";
        await StartTask("send it");
        session.Reply("click #3\ndone");
        await Sent(2);
        Has(1, "You wrote done, but the screen didn't change after “Click #3”");
        Lacks(1, "looks the same");
        Check.True(controller.Phase != AgentPhase.Idle);
        session.Reply("done");
        await Idle();
        Check.False(ui.Said.Contains("I'm not certain the last step worked."));
    }

    [Test] public async Task ASecondRefusedDoneEndsTheTaskUncertain()
    {
        ShortDoneCheck();
        perception.FixedWindowTitle = "Compose";
        await StartTask("send it");
        session.Reply("click #3\ndone");
        await Sent(2);
        session.Reply("key return\ndone");
        await Idle();
        Check.Equal(2, session.Sent.Count);
        Check.Equal("I'm not certain the last step worked.", ui.Said[^1]);
    }

    [Test] public async Task DoneFinishesAsSoonAsTheScreenChanges()
    {
        controller.DoneCheckInterval = Ms(10);
        perception.FixedWindowTitle = "Compose";
        await StartTask("send it");
        session.Reply("click #3\ndone");
        await Until(() => perception.Calls.Count >= 3);
        perception.FixedWindowTitle = null; // The message went out.
        await Idle();
        Check.Equal(1, session.Sent.Count);
    }

    [Test] public async Task TheDoneCheckIsTheSettle()
    {
        // The timeout counts from the end of the batch: a first look past it is the only look.
        settings = settings with { SettleDelayMs = 90 }; // Past the timeout even if the timer fires a little early.
        ShortDoneCheck(60);
        perception.FixedWindowTitle = "Compose";
        await StartTask("send it");
        session.Reply("click #3\ndone");
        await Sent(2);
        Calls(false, false);
    }

    [Test] public async Task DoneAfterAWorkingClickCostsOneLook()
    {
        await StartTask();
        session.Reply("click #3\ndone");
        await Idle();
        Calls(false, false);
        Check.Equal(1, session.Sent.Count);
    }

    [Test] public async Task DoneWithoutACommitFinishesWithoutLooking()
    {
        await StartTask();
        session.Reply("scroll down 5\ndone");
        await Idle();
        Calls(false);
    }

    [Test] public async Task LinesAfterDoneDontRun()
    {
        await StartTask();
        session.Reply("done\nclick #3");
        await Idle();
        Enqueued();
    }

    [Test] public async Task LinesAfterLookDontRun()
    {
        await StartTask();
        session.Reply("click #1\nlook\nclick #2\n");
        await Sent(2);
        Enqueued(Click(1));
        Has(1, "1 line(s) after look were not run");
    }

    // ---- Instant commands and the frontmost app

    [Test] public async Task AppSpecificShortcutGoesToTheModelOutsideABrowser()
    {
        settings = settings with { InstantCommands = true };
        controller.FrontmostAppId = () => "outlook";
        controller.Submit("refresh", InputSource.Voice);
        await Sent(1);
        Enqueued(); // Ctrl+R would be Reply in Outlook.
    }

    [Test] public async Task ShortcutsGoToTheModelWhenGlideIsInFront()
    {
        settings = settings with { InstantCommands = true };
        controller.FrontmostIsSelf = () => true;
        controller.Submit("paste", InputSource.Voice);
        await Sent(1);
        Enqueued();
    }

    [Test] public async Task BrowserShortcutRunsInstantlyInABrowser()
    {
        settings = settings with { InstantCommands = true };
        controller.FrontmostAppId = () => "chrome";
        controller.Submit("refresh", InputSource.Voice);
        await Until(() => controller.Phase == AgentPhase.Idle && executor.Performed.Count > 0);
        Check.Seq([new GlideAction.Key(new KeyCombo("r", KeyModifier.Control))], executor.Performed);
        Check.Equal(0, session.Sent.Count);
    }

    [Test] public async Task AgainRepeatsAnInstantScroll()
    {
        settings = settings with { InstantCommands = true };
        controller.Submit("scroll down a lot", InputSource.Voice);
        await Until(() => controller.Phase == AgentPhase.Idle && executor.Performed.Count == 1);
        controller.Submit("again", InputSource.Voice);
        await Until(() => controller.Phase == AgentPhase.Idle && executor.Performed.Count == 2);
        var scroll = new GlideAction.Scroll(null, 0, 15);
        Check.Seq([scroll, scroll], executor.Performed);
        Check.Equal(0, session.Sent.Count);
    }

    // ---- Errors

    [Test] public async Task AuthErrorFromCliOutput()
    {
        await StartTask();
        const string text = "Not logged in · Please run /login";
        session.Push(new ModelEvent.Assistant(text, true),
            Result(new TurnResult { IsError = true, Subtype = "success", Text = text, TerminalReason = "api_error" }));
        Check.Seq(["Claude Code rejected its sign-in. Open a terminal, run claude, and sign in again."], ui.Errors);
        Check.Equal(AgentPhaseKind.Error, controller.Phase.Kind);
        Check.Contains("sign in again", controller.Phase.Message);
        Enqueued();
    }

    [Test] public async Task GenericErrorResult()
    {
        await StartTask();
        session.Push(Result(new TurnResult { IsError = true, Subtype = "error_during_execution", Text = "Overloaded" }));
        Check.Seq(["Overloaded"], ui.Errors);
        Check.Equal(AgentPhase.Error("Overloaded"), controller.Phase);
        controller.Submit("again");
        await Sent(2);
        Check.Seq(["open safari", "again"], ui.Tasks);
    }

    [Test] public async Task CliNoticeWithoutModelOutputIsAnError()
    {
        await StartTask();
        session.Push(new ModelEvent.Assistant("API Error: 529 overloaded", true), Result(Ok));
        Check.Seq(["API Error: 529 overloaded"], ui.Errors);
        Check.Equal(AgentPhase.Error("API Error: 529 overloaded"), controller.Phase);
    }

    [Test] public void ExecutorFailureShowsActivity()
    {
        controller.ExecutorDidFail(Click(4), "element not found");
        Check.Equal("Couldn't click #4: element not found", ui.Activities[^1]);
        controller.ExecutorWillPerform(Click(4), "Click #4");
        Check.Equal("Click #4", ui.Activities[^1]);
    }

    [Test] public async Task LongConversationRestartsBeforeTheNextTask()
    {
        for (int i = 0; i <= AgentController.MaxConversationTurns; i++)
        {
            controller.Submit($"question {i}");
            await Sent(i + 1);
            session.Reply("say \"answer\"");
            await Idle();
        }
        Check.Equal(0, session.Restarts);
        controller.Submit("one more");
        Check.Equal(1, session.Restarts);
        await Sent(AgentController.MaxConversationTurns + 2);
    }

    [Test] public async Task LargeConversationStartsFreshBeforeTheNextTask()
    {
        await StartTask();
        session.Reply("say \"hi\"", new TurnResult { Subtype = "success", InputTokens = 40, OutputTokens = 200, CacheReadTokens = 45_000, CacheCreationTokens = 6_000 });
        await Idle();
        Check.Equal(0, session.Restarts);
        controller.Submit("next");
        Check.Equal(1, session.Restarts);
        await Sent(2);
    }

    [Test] public async Task KeepGoingAfterTheStepLimitKeepsTheConversation()
    {
        settings = settings with { MaxStepsPerTask = 0 };
        var big = new TurnResult { Subtype = "success", CacheReadTokens = 80_000 };
        await StartTask();
        session.Reply("click #1\n", big);
        await Idle();
        Check.Equal("I paused after 0 steps. Say \"keep going\" to continue.", ui.Said[^1]);
        controller.Submit("keep going");
        Check.Equal(0, session.Restarts);
        await Sent(2);
        session.Reply("say \"ok\"", big);
        await Idle();
        controller.Submit("something else");
        Check.Equal(1, session.Restarts);
    }

    private int lookups;
    private void Lookup(Func<bool> found) => controller.LocateCli = async _ =>
    {
        lookups++;
        await Task.Delay(30);
        return found();
    };

    [Test] public async Task CliNotFound()
    {
        session.StartError = ModelSessionException.CliNotFound();
        Lookup(() => false);
        controller.Submit("open safari");
        Check.Equal(AgentPhase.Starting, controller.Phase);
        Check.Equal(0, ui.Errors.Count);
        string expected = ModelSessionException.CliNotFound().Message;
        await Until(() => ui.Errors.Count > 0);
        Check.Seq([expected], ui.Errors);
        Check.Equal(AgentPhase.Error(expected), controller.Phase);
        Check.Equal(1, lookups);
        await Pause();
        Check.Equal(0, session.Sent.Count);
    }

    [Test] public async Task CliFoundByTheBackgroundLookupStartsTheTask()
    {
        session.StartError = ModelSessionException.CliNotFound();
        Lookup(() => { session.StartError = null; return true; });
        controller.Submit("open safari");
        controller.Submit("in a private window"); // Folds into the waiting first message.
        Check.Equal(AgentPhase.Starting, controller.Phase);
        await Sent(1);
        SaysUser(0, "open safari; in a private window");
        Check.Equal(1, session.Starts);
        await Pause();
        Check.Equal(1, session.Sent.Count);
        Check.Equal(0, ui.Errors.Count);
    }

    [Test] public async Task PrewarmLooksForTheCliInTheBackground()
    {
        session.StartError = ModelSessionException.CliNotFound();
        Lookup(() => { session.StartError = null; return true; });
        controller.Prewarm();
        controller.Prewarm(); // One lookup at a time.
        Check.False(session.IsRunning);
        await Until(() => session.IsRunning);
        Check.Equal(1, lookups);
        Check.Equal(1, session.Starts);
        Check.Equal(AgentPhase.Idle, controller.Phase);
    }

    [Test] public async Task SessionTerminationWhileBusy()
    {
        await StartTask();
        session.IsRunning = false;
        session.TerminationHandler?.Invoke("Error: boom");
        Check.Equal(AgentPhaseKind.Error, controller.Phase.Kind);
        Check.True(controller.Phase.Message!.StartsWith("The model's local process stopped unexpectedly."));
        Check.Contains("Error: boom", controller.Phase.Message);
        Check.Equal(1, ui.Errors.Count);
        controller.Submit("retry");
        await Sent(2);
        Check.Equal(2, session.Starts);
    }

    [Test] public void SessionTerminationWhileIdleIsSilent()
    {
        session.TerminationHandler?.Invoke("bye");
        Check.Equal(0, ui.Errors.Count);
        Check.Equal(AgentPhase.Idle, controller.Phase);
    }

    // ---- Takeover

    [Test] public async Task UserTakeOverDropsStaleCommandsAndResumesFromAFreshLook()
    {
        await StartTask();
        session.Push(Start, Delta("click #1\n"));
        Check.Equal(AgentPhase.Acting, controller.Phase);
        int cancels = executor.CancelCount;
        controller.UserTookOver();
        Check.True(executor.IsPaused);
        Check.Equal(AgentPhase.Paused, controller.Phase);
        Check.True(executor.CancelCount > cancels);
        Check.Equal(1, session.Interrupts);
        session.Push(Delta("type \"Hi Sam\\n\"\n"), Stop, WasInterrupted);
        Enqueued(Click(1));
        Check.Equal(AgentPhase.Paused, controller.Phase);
        await Pause();
        Check.Equal(1, session.Sent.Count);
        controller.UserResumed();
        Check.False(executor.IsPaused);
        Check.Equal(AgentPhase.Thinking, controller.Phase);
        await Sent(2);
        Has(1, "Window 2");
        Has(1, "The user took over the mouse and keyboard");
        Check.True(session.Text(1).EndsWith(Continue));
        session.Reply("click #3\ndone");
        await Idle();
        Enqueued(Click(1), Click(3));
    }

    [Test] public async Task TakeoverBetweenTurnsAbandonsTheContinuation()
    {
        await StartTask();
        perception.HoldNext = true;
        session.Reply("click #1\n");
        await Until(() => perception.IsHolding);
        controller.UserTookOver();
        perception.Release();
        await Pause();
        Check.Equal(1, session.Sent.Count);
        controller.UserResumed();
        await Sent(2);
        Has(1, "The user took over the mouse and keyboard");
    }

    [Test] public async Task TakeoverBeforeTheFirstMessageSendsTheTaskOnResume()
    {
        perception.HoldNext = true;
        controller.Submit("open safari");
        await Until(() => perception.IsHolding);
        controller.UserTookOver();
        perception.Release();
        await Pause();
        Check.Equal(0, session.Sent.Count);
        controller.UserResumed();
        await Sent(1);
        SaysUser(0, "open safari");
    }

    [Test] public async Task SteerWhilePausedEndsThePause()
    {
        await StartTask("a");
        session.Push(Start, Delta("click #1\n"));
        controller.UserTookOver();
        session.Push(WasInterrupted);
        controller.Submit("b");
        Check.False(executor.IsPaused);
        await Sent(2);
        SaysUser(1, "b");
        controller.UserResumed(); // Late idle notification: nothing more to do.
        await Pause();
        Check.Equal(2, session.Sent.Count);
    }

    [Test] public void TakeoverIgnoredWhenIdle()
    {
        controller.UserTookOver();
        Check.False(executor.IsPaused);
        Check.Equal(AgentPhase.Idle, controller.Phase);
        controller.UserResumed();
        Check.Equal(AgentPhase.Idle, controller.Phase);
    }

    // ---- Screenshots

    [Test] public async Task ScreenshotPolicyAlwaysStillAllowsTheWindowCrop()
    {
        settings = settings with { ScreenshotPolicy = ScreenshotPolicy.Always };
        await StartTask();
        Calls(true);
        Check.True(session.Sent[0].Image is not null);
        Check.Seq([false], perception.WholeDisplayRequests);
    }

    [Test] public async Task ScreenshotPolicyNever()
    {
        settings = settings with { ScreenshotPolicy = ScreenshotPolicy.Never };
        perception.ElementCount = 0;
        await StartTask();
        Calls(false);
        Check.Null(session.Sent[0].Image);
        session.Reply("look screenshot\n");
        await Sent(2);
        Calls(false, false);
        Check.Null(session.Sent[1].Image);
    }

    [Test] public async Task AutoAddsScreenshotForSparseElementLists()
    {
        perception.ElementCount = 2;
        perception.MenuItems = 8; // Menu bar items don't count.
        await StartTask();
        Calls(false, true);
        Check.True(session.Sent[0].Image is not null);
        Has(0, "screenshot: attached");
    }

    [Test] public async Task AutoAddsScreenshotWithoutAccessibility()
    {
        perception.AccessibilityAvailable = false;
        await StartTask();
        Calls(false, true);
        Check.True(session.Sent[0].Image is not null);
    }

    [Test] public async Task AutoSkipsScreenshotWithoutScreenRecording()
    {
        perception.ElementCount = 0;
        perception.ScreenRecordingAvailable = false;
        await StartTask();
        Calls(false);
    }

    [Test] public async Task AutoTakesAWholeDisplayScreenshotWhenTheModelAsks()
    {
        await StartTask();
        Calls(false);
        Check.Null(session.Sent[0].Image);
        session.Reply("look screenshot\n");
        await Sent(2);
        Calls(false, true);
        Check.True(session.Sent[1].Image is not null);
        Check.True(perception.WholeDisplayRequests[^1]);
        session.Reply("look\n");
        await Sent(3);
        Check.Null(session.Sent[2].Image);
        Check.False(perception.WholeDisplayRequests[^1]);
    }

    private sealed class OnePassPerception : IPerceiving
    {
        public int OnePassCalls, PlainCalls;
        private static ScreenObservation Game => new() { AppName = "Game", Canvas = Canvas.Unknown };
        public Task<ScreenObservation> Observe(bool includeScreenshot, bool wholeDisplay = false, CancellationToken ct = default)
        {
            PlainCalls++;
            return Task.FromResult(Game with { ScreenshotJpeg = includeScreenshot ? [0xFF] : null });
        }
        public Task<ScreenObservation> ObserveIf(Func<ScreenObservation, bool> needsScreenshot, bool wholeDisplay = false, CancellationToken ct = default)
        {
            OnePassCalls++;
            var o = Game;
            return Task.FromResult(needsScreenshot(o) ? o with { ScreenshotJpeg = [0xFF, 0xD8] } : o);
        }
    }

    [Test] public async Task PerceptionCanDecideOnTheScreenshotInOnePass()
    {
        var onePass = new OnePassPerception();
        var other = new MockSession();
        new AgentController(other, onePass, new MockExecutor(), new MockUI(), () => settings).Submit("play");
        await Until(() => other.Sent.Count == 1);
        Check.Equal(1, onePass.OnePassCalls);
        Check.Equal(0, onePass.PlainCalls);
        Check.True(other.Sent[0].Image is not null);
    }

    [Test] public void ScreenshotDecisionTable()
    {
        var rich = new ScreenObservation
        {
            AppName = "A", Canvas = Canvas.Unknown,
            Elements = Enumerable.Range(0, 10).Select(i => new UIElementInfo { Id = i, Role = "AXButton" }).ToList(),
        };
        var sparse = new ScreenObservation { AppName = "A", Canvas = Canvas.Unknown };
        bool Decide(ScreenshotPolicy p, bool asked, ScreenObservation o) => AgentController.NeedsScreenshot(p, asked, o, 5);
        Check.True(Decide(ScreenshotPolicy.Always, false, rich));
        Check.False(Decide(ScreenshotPolicy.Never, true, sparse));
        Check.False(Decide(ScreenshotPolicy.Auto, false, rich));
        Check.True(Decide(ScreenshotPolicy.Auto, true, rich));
        Check.True(Decide(ScreenshotPolicy.Auto, false, sparse));
        Check.True(Decide(ScreenshotPolicy.Auto, false, rich with { AccessibilityAvailable = false }));
    }

    // ---- Session lifecycle

    [Test] public void PrewarmStartsTheSession()
    {
        controller.Prewarm();
        Check.True(session.IsRunning);
        controller.Prewarm();
        Check.Equal(1, session.Starts);
    }

    [Test] public async Task NewConversationRestarts()
    {
        await StartTask();
        controller.NewConversation();
        Check.Equal(1, session.Restarts);
        Check.Equal(1, session.Interrupts);
        Check.Equal(AgentPhase.Idle, controller.Phase);
        controller.Submit("next");
        await Sent(2);
        session.Reply("click #2\ndone");
        await Idle();
        Enqueued(Click(2));
    }

    [Test] public void SettingsChangedRestartsOnlyForLaunchSettings()
    {
        controller.Prewarm();
        settings = settings with { ScreenshotPolicy = ScreenshotPolicy.Always };
        controller.SettingsChanged();
        Check.Equal(0, session.Restarts);
        settings = settings with { Model = "sonnet" };
        controller.SettingsChanged();
        Check.Equal(1, session.Restarts);
    }

    [Test] public async Task ModelPickedJustBeforeSubmittingIsUsed()
    {
        controller.Prewarm();
        settings = settings with { Model = "opus" }; // SettingsChanged() hasn't arrived yet.
        controller.Submit("open safari");
        Check.Equal(1, session.Restarts);
        await Sent(1);
        controller.SettingsChanged();
        Check.Equal(1, session.Restarts);
    }

    [Test] public async Task SettingsChangedWhileBusyRestartsBeforeNextTask()
    {
        await StartTask();
        settings = settings with { Model = "opus" };
        controller.SettingsChanged();
        Check.Equal(0, session.Restarts);
        session.Reply("done");
        await Idle();
        Check.Equal(0, session.Restarts);
        controller.Submit("next");
        Check.Equal(1, session.Restarts);
        await Sent(2);
    }
}

/// The loop writing screens as change lists and checking targets against the whole screen.
public sealed class ScreenChangeListLoopTests : AgentLoopTest
{
    public ScreenChangeListLoopTests() => perception.FixedWindowTitle = "Same";

    private bool IsFull(int message) => session.Text(message).Contains("\nelements:\n");
    private new Task StartTask(string text = "tidy the inbox") => base.StartTask(text);

    private async Task ReplyAndWait(string reply, int message, TurnResult? result = null)
    {
        session.Reply(reply, result);
        await Sent(message);
    }

    [Test] public async Task TheTaskGoesOutInFullAndTheSameWindowAfterwardsAsAChangeList()
    {
        await StartTask();
        Check.True(IsFull(0));
        perception.Labels[4] = "Archive";
        await ReplyAndWait("click #3\n", 2);
        var second = session.Text(1);
        Check.False(IsFull(1), second);
        Check.Contains("elements: same window as the full list at", second);
        Check.Contains("changed:\n#4 button \"Archive\"", second);
        Check.NotContains("#5 button", second);
        Check.True(second.EndsWith("Continue the task. Reply with commands only."));
    }

    [Test] public async Task AnotherWindowGoesOutInFull()
    {
        perception.FixedWindowTitle = null;
        await StartTask();
        await ReplyAndWait("click #3\n", 2);
        Check.True(IsFull(1));
    }

    [Test] public async Task IdsListedOnlyInTheFullListStillWorkAndRemovedOnesAreRefused()
    {
        await StartTask();
        perception.ElementCount = 18;
        await ReplyAndWait("click #3\n", 2);
        Check.Contains("removed: #19 #20", session.Text(1));
        Check.NotContains("#5 button", session.Text(1));
        await ReplyAndWait("click #5\n", 3);
        Check.Seq([Click(3), Click(5)], executor.Enqueued);
        await ReplyAndWait("click #20\n", 4);
        Check.Seq([Click(3), Click(5)], executor.Enqueued);
        Check.Contains("no #20 in the latest screen", session.Text(3));
        Check.True(IsFull(3));
    }

    [Test] public async Task AFailedStepSendsTheFullList()
    {
        await StartTask();
        executor.FailNext = "#1 is no longer on screen";
        await ReplyAndWait("click #1\n", 2);
        Check.True(IsFull(1));
        await ReplyAndWait("click #2\n", 3);
        Check.False(IsFull(2));
    }

    [Test] public async Task ASessionThatMayHaveDroppedOldScreensGetsFullLists()
    {
        session.KeepsEarlierScreens = false;
        await StartTask();
        await ReplyAndWait("click #3\n", 2);
        Check.True(IsFull(1));
    }

    [Test] public async Task ALargeConversationGetsFullLists()
    {
        await StartTask();
        await ReplyAndWait("click #3\n", 2, new TurnResult { Subtype = "success", Text = "", InputTokens = 120_000 });
        Check.True(IsFull(1));
    }

    [Test] public async Task AFormatReminderCarriesTheFullList()
    {
        await StartTask();
        await ReplyAndWait("click #3\n", 2);
        await ReplyAndWait("key cmd+bogus\n", 3);
        Check.Contains("Your last reply could not be run", session.Text(2));
        Check.True(IsFull(2));
    }

    [Test] public async Task ANewTaskAndASteerGoOutInFull()
    {
        await StartTask();
        await ReplyAndWait("click #3\n", 2);
        controller.Submit("actually archive it");
        session.Push(Events.WasInterrupted);
        await Sent(3);
        Check.Contains("New instruction while you were working", session.Text(2));
        Check.True(IsFull(2));
        session.Reply("done");
        await Idle();
        controller.Submit("next task");
        await Sent(4);
        Check.True(IsFull(3));
    }

    [Test] public async Task TheScreenAfterATakeoverGoesOutInFull()
    {
        await StartTask();
        session.Push(Events.Start, Events.Delta("click #1\n"));
        controller.UserTookOver();
        session.Push(Events.Stop, Events.WasInterrupted);
        controller.UserResumed();
        await Sent(2);
        Check.True(IsFull(1));
    }

    [Test] public async Task ANewConversationStartsWithAFullList()
    {
        await StartTask();
        session.Reply("done");
        await Idle();
        controller.NewConversation();
        controller.Submit("again");
        await Sent(2);
        Check.True(IsFull(1));
    }
}

using Glide.Core;

namespace Glide.Tests;

public sealed class SettleTrackerTests
{
    private static TimeSpan Ms(int v) => TimeSpan.FromMilliseconds(v);
    private static readonly SettleTracker.Plan Plan = new([Ms(150), Ms(250), Ms(500)], Ms(100), Ms(1000));
    private static SettleTracker.Step Wait(int ms) => new SettleTracker.Step.Wait(Ms(ms));
    private static readonly SettleTracker.Step Changed = new SettleTracker.Step.Finish(SettleTracker.Outcome.Changed);
    private static readonly SettleTracker.Step Unchanged = new SettleTracker.Step.Finish(SettleTracker.Outcome.Unchanged);
    private static readonly SettleTracker.Step Unknown = new SettleTracker.Step.Finish(SettleTracker.Outcome.Unknown);

    [Test] public void FirstLookChangeAndIncomparableScreens()
    {
        var t = new SettleTracker(1, Plan);
        Check.Equal(Changed, t.Record(2, Ms(150)));
        Check.Equal(1, t.Reads);
        Check.Equal(Unknown, new SettleTracker(1, Plan).Record(null, Ms(150)));
        Check.Equal(Unknown, new SettleTracker(null, Plan).Record(1, Ms(150)));
    }

    [Test] public void UnchangedScreenIsLookedAtUntilTheCap()
    {
        var t = new SettleTracker(1, Plan);
        Check.Equal(Wait(150), t.Record(1, Ms(200)));
        Check.Equal(Wait(250), t.Record(1, Ms(360)));
        Check.Equal(Wait(380), t.Record(1, Ms(620)));
        Check.Equal(Unchanged, t.Record(1, Ms(1010)));
        Check.Equal(4, t.Reads);
        var repeat = new SettleTracker(1, new SettleTracker.Plan([Ms(10), Ms(20)], null, Ms(1000)));
        Check.Equal(Wait(10), repeat.Record(1, Ms(0)));
        Check.Equal(Wait(20), repeat.Record(1, Ms(10)));
        Check.Equal(Wait(20), repeat.Record(1, Ms(30)));
        Check.Equal(Unchanged, new SettleTracker(1, new SettleTracker.Plan([], Ms(100), Ms(1000))).Record(1, Ms(150)));
        Check.Equal(Unchanged, new SettleTracker(1, Plan).Record(1, Ms(1200)));
    }

    [Test] public void ALateChangeWaitsForTwoMatchingLooks()
    {
        var t = new SettleTracker(1, Plan);
        Check.Equal(Wait(150), t.Record(1, Ms(200)));
        Check.Equal(Wait(100), t.Record(2, Ms(360)));
        Check.Equal(Wait(100), t.Record(3, Ms(470)));
        Check.Equal(Changed, t.Record(3, Ms(580)));
        var moving = new SettleTracker(1, Plan);
        moving.Record(1, Ms(200));
        Check.Equal(Wait(50), moving.Record(2, Ms(950)));
        Check.Equal(Changed, moving.Record(3, Ms(1005)));
    }

    [Test] public void DoneCheckPlanAndGoal()
    {
        var done = new SettleTracker.Plan([Ms(150)], null, Ms(1500));
        var t = new SettleTracker(1, done);
        Check.Equal(Wait(150), t.Record(1, Ms(150)));
        Check.Equal(Changed, t.Record(2, Ms(320)));
        var goal = new SettleTracker(1, done);
        Check.Equal(Wait(150), goal.Record(null, Ms(150), false));
        Check.Equal(Changed, goal.Record(1, Ms(320), true));
    }

    private static readonly GlideAction Click = new GlideAction.Click(new Target.Element(3));
    private static readonly GlideAction Copy = new GlideAction.Key(new KeyCombo("c", KeyModifier.Control));

    [Test] public void TheTreeCantShowPixelOnlyEffects()
    {
        GlideAction point = new GlideAction.Click(new Target.Point(new PointD(400, 300)));
        Check.True(SettleTracker.TreeCanShowEffect([Click], false));
        Check.True(SettleTracker.TreeCanShowEffect([point, new GlideAction.Key(new KeyCombo("return"))], false));
        Check.False(SettleTracker.TreeCanShowEffect([Click, point], false));
        Check.False(SettleTracker.TreeCanShowEffect([new GlideAction.Drag(new Target.Element(1), new Target.Element(2))], false));
        Check.False(SettleTracker.TreeCanShowEffect([Click], true));
    }

    [Test] public void WhichBatchesAreWorthLookingAgainFor()
    {
        Check.True(SettleTracker.ExpectsVisibleChange([Click]));
        Check.True(SettleTracker.ExpectsVisibleChange([new GlideAction.TypeText("hi")]));
        Check.True(SettleTracker.ExpectsVisibleChange([new GlideAction.Open("Safari")]));
        Check.True(SettleTracker.ExpectsVisibleChange([new GlideAction.Key(new KeyCombo("return"))]));
        Check.True(SettleTracker.ExpectsVisibleChange([Copy, Click]));
        Check.False(SettleTracker.ExpectsVisibleChange([]));
        Check.False(SettleTracker.ExpectsVisibleChange([new GlideAction.Move(new Target.Element(3))]));
        Check.False(SettleTracker.ExpectsVisibleChange([Copy]));
        Check.False(SettleTracker.ExpectsVisibleChange([new GlideAction.Wait(100), new GlideAction.Say("hi")]));
    }
}

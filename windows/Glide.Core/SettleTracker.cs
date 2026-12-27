namespace Glide.Core;

/// When to read the screen again after a batch of commands, until it shows their effect.
///
/// The agent loop takes its first look a short fixed delay after the batch. Only when that look still matches
/// the screen the batch acted on does it look again, on a growing schedule, until the first change or `Cap`.
/// A change first seen on such a late look usually means a slow app in the middle of updating, so the tracker
/// then waits for two reads in a row that match. A change on the first look is taken as is.
///
/// Pure: the caller reads and sleeps and passes in what it saw and when (from the end of the batch). Screens are
/// compared by ScreenFingerprint; with no fingerprint nothing can be told apart, so the first look is used.
public sealed class SettleTracker
{
    /// `RecheckWaits`: waits before each look again while the screen still matches; the last one repeats; empty:
    /// never look again. `Quiet`: after a late change, wait this long until two looks match; null: finish at the
    /// first change. `Cap`: no look starts later than this after the batch ended.
    public sealed record Plan(IReadOnlyList<TimeSpan> RecheckWaits, TimeSpan? Quiet, TimeSpan Cap);

    public enum Outcome
    {
        /// The screen showed a change (or the goal was met).
        Changed,
        /// It still matched the screen the batch acted on when the plan ran out.
        Unchanged,
        /// The screens can't be compared.
        Unknown,
    }

    public abstract record Step
    {
        /// Sleep this long, read the screen and record it.
        public sealed record Wait(TimeSpan Duration) : Step;
        /// Use the last read.
        public sealed record Finish(Outcome Outcome) : Step;
    }

    private readonly Plan plan;
    /// The fingerprint of the screen the batch acted on.
    public int? Baseline { get; }
    /// Reads recorded so far.
    public int Reads { get; private set; }
    private int? previous;
    private bool sawChange;

    public SettleTracker(int? baseline, Plan plan)
    {
        Baseline = baseline;
        this.plan = plan;
    }

    private static Step Wait(TimeSpan a, TimeSpan b) => new Step.Wait(a < b ? a : b);

    /// Records a read and says what to do next. `goalMet`: what the caller waits for, when it isn't simply "the
    /// screen changed" (the done check also waits for an opened app); null: the fingerprint differs from Baseline.
    public Step Record(int? fingerprint, TimeSpan elapsed, bool? goalMet = null)
    {
        Reads++;
        int? last = previous;
        previous = fingerprint;
        if (sawChange)
        {
            if (fingerprint == last || elapsed >= plan.Cap) return new Step.Finish(Outcome.Changed);
            return Wait(plan.Quiet ?? TimeSpan.Zero, plan.Cap - elapsed);
        }
        bool met;
        if (goalMet is { } g) met = g;
        else if (fingerprint is null || Baseline is null) return new Step.Finish(Outcome.Unknown);
        else met = fingerprint != Baseline;
        if (met)
        {
            if (Reads <= 1 || plan.Quiet is not { } quiet || quiet <= TimeSpan.Zero || elapsed >= plan.Cap)
                return new Step.Finish(Outcome.Changed);
            sawChange = true;
            return Wait(quiet, plan.Cap - elapsed);
        }
        var waits = plan.RecheckWaits;
        if (elapsed >= plan.Cap || waits.Count == 0) return new Step.Finish(Outcome.Unchanged);
        return Wait(Reads <= waits.Count ? waits[Reads - 1] : waits[^1], plan.Cap - elapsed);
    }

    /// Whether the accessibility tree can show the batch's effect. A batch ending in a click or drag at a point
    /// (a canvas, a map), or one on a sparse screen, changes pixels the tree doesn't describe: looking again
    /// for a change there would only run to the cap.
    public static bool TreeCanShowEffect(IReadOnlyList<GlideAction> batch, bool actedOnSparseScreen) =>
        !actedOnSparseScreen
        && batch.LastOrDefault(a => a.TouchesUI) is not (GlideAction.Click { Target: Target.Point } or GlideAction.Drag);

    /// Whether some command in the batch normally shows on screen. Moving the pointer and copying (Ctrl+C)
    /// usually don't, and waiting for them would only delay the next turn.
    public static bool ExpectsVisibleChange(IReadOnlyList<GlideAction> batch) => batch.Any(a => a switch
    {
        GlideAction.Move or GlideAction.LetGo or GlideAction.Hold { Keep: true } => false,
        GlideAction.Key k => !k.Combos.All(c => c.Key == "c" && c.Modifiers is [KeyModifier.Control]),
        _ => a.TouchesUI,
    });
}

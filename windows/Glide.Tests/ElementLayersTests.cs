using Glide.Core;

namespace Glide.Tests;

public sealed class ElementLayersTests
{
    [Test] public void LayerRolesAndSubroles()
    {
        Check.Equal<ElementLayer?>(ElementLayer.Sheet, ElementLayers.Layer("AXSheet", null));
        Check.Equal<ElementLayer?>(ElementLayer.Popover, ElementLayers.Layer("AXPopover", null));
        Check.Equal<ElementLayer?>(ElementLayer.Menu, ElementLayers.Layer("AXMenu", null));
        foreach (var (role, sub) in new[] { ("AXWindow", "AXDialog"), ("AXWindow", "AXSystemDialog"), ("AXGroup", "AXApplicationDialog"), ("AXGroup", "AXApplicationAlertDialog") })
            Check.Equal<ElementLayer?>(ElementLayer.Dialog, ElementLayers.Layer(role, sub), sub);
        foreach (var (role, sub) in new[] { ("AXWindow", "AXStandardWindow"), ("AXWindow", "AXFloatingWindow"), ("AXGroup", null), ("AXMenuBar", (string?)null) })
            Check.True(ElementLayers.Layer(role, sub) is null, role);
    }

    [Test] public void OnlyTheFocusedDialogWindowIsALayer()
    {
        Check.Equal<ElementLayer?>(ElementLayer.Dialog, ElementLayers.Layer("AXWindow", "AXDialog", true));
        Check.True(ElementLayers.Layer("AXWindow", "AXDialog", false) is null);
        Check.Equal<ElementLayer?>(ElementLayer.Sheet, ElementLayers.Layer("AXSheet", null, false));
        Check.Equal<ElementLayer?>(ElementLayer.Dialog, ElementLayers.Layer("AXGroup", "AXApplicationDialog", false));
        Check.Equal<ElementLayer?>(ElementLayer.Popover, ElementLayers.Layer("AXPopover", null, false));
    }

    [Test] public void DialogTextJoinsAndIsCapped()
    {
        Check.Equal("Delete 3 items? This cannot be undone.",
            ElementLayers.DialogText("Delete 3 items?", ["  This cannot\n be undone. ", "delete 3 items?"]));
        Check.Equal("Save changes?", ElementLayers.DialogText(null, ["Save changes?"]));
        Check.Null(ElementLayers.DialogText("  ", ["", "\n"]));
        var text = Check.NotNull(ElementLayers.DialogText("Title", [new string('a', 300)]));
        Check.Equal(ElementLayers.DialogTextLimit, text.Length);
        Check.True(text.EndsWith('…'));
        var many = Check.NotNull(ElementLayers.DialogText(null, Enumerable.Range(1, 100).Select(i => $"Line {i}."), 30));
        Check.Equal(30, many.Length);
        Check.True(many.StartsWith("Line 1. Line 2."));
    }

    private static ElementSelection.Entry Entry(bool layered, ElementSelection.Tier tier = ElementSelection.Tier.Interactive,
        bool focused = false, string label = "", double y = 0) => new(layered, focused, tier, label, new RectD(0, y, 40, 10));
    private const ElementSelection.Tier Text = ElementSelection.Tier.Text, Structure = ElementSelection.Tier.Structure;

    [Test] public void LayerElementsSurviveTheCap()
    {
        List<ElementSelection.Entry> entries = [Entry(true, label: "Delete"), Entry(true, label: "Cancel", y: 1), Entry(true, Text, label: "This cannot be undone", y: 2)];
        entries.AddRange(Enumerable.Range(0, 300).Select(i => Entry(false, label: $"Link {i}", y: 10 + i)));
        var result = ElementSelection.Choose(entries, 50, 120, 80);
        Check.Seq([0, 1, 2], result.Chosen.Take(3));
        Check.Equal(50, result.Chosen.Count);
        Check.True(result.Truncated);
    }

    [Test] public void LayerBudgetLeavesRoomForTheRest()
    {
        var entries = Enumerable.Range(0, 200).Select(i => Entry(true, label: $"Popover {i}", y: i)).ToList();
        entries.Add(Entry(false, focused: true, label: "Focused field", y: 500));
        var result = ElementSelection.Choose(entries, 150, 120, 80);
        Check.Equal(150, result.Chosen.Count);
        Check.True(result.Chosen.Contains(200));
        Check.Equal(149, result.Chosen.Count(i => i < 200));
        Check.True(result.Truncated);
    }

    [Test] public void WithoutLayersThePrioritiesAreUnchanged()
    {
        ElementSelection.Entry[] entries =
        [
            Entry(false, Text, label: "Note"), Entry(false, Structure, label: "Row", y: 1), Entry(false, label: "Button", y: 2),
            Entry(false, Text, focused: true, label: "Focused text", y: 3), Entry(false, label: "Button", y: 2),
        ];
        var all = ElementSelection.Choose(entries, 10, 120, 80);
        Check.Seq([0, 1, 2, 3], all.Chosen);
        Check.False(all.Truncated);
        var two = ElementSelection.Choose(entries, 2, 120, 80);
        Check.Seq([2, 3], two.Chosen);
        Check.True(two.Truncated);
        var noTexts = ElementSelection.Choose(entries, 10, 120, 0);
        Check.Seq([1, 2, 3], noTexts.Chosen);
        Check.True(noTexts.Truncated);
    }
}

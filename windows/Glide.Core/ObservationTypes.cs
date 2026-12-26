namespace Glide.Core;

/// A surface drawn on top of a window. Controls in a layer are what clicks and keys reach while it is open.
public enum ElementLayer { Menu, Popover, Sheet, Dialog }

/// One UI element of the front window. Roles keep the original app's "AX…" names ("AXButton", "AXTextField");
/// the Windows perception layer maps UI Automation control types to them, so the checks stay the same.
public sealed record UIElementInfo
{
    /// Id the model uses (`#12`); stays the same while the element stays on screen (ElementIDTracker).
    public int Id { get; init; }
    public required string Role { get; init; }
    public string? Subrole { get; init; }
    public string Label { get; init; } = "";
    /// Text field contents, checkbox "0"/"1", slider value. Null for password fields.
    public string? Value { get; init; }
    /// Screen pixels.
    public RectD Frame { get; init; }
    public bool Enabled { get; init; } = true;
    public bool Focused { get; init; }
    public bool Selected { get; init; }
    /// Top-level item of a menu bar, or a taskbar item: not counted when judging whether a screen is sparse.
    public bool IsMenuBarItem { get; init; }
    public ElementLayer? Layer { get; init; }
    /// The text of the dialog or popover the element is in, for judging what its buttons confirm.
    public string? Dialog { get; init; }
    /// Full length of the value when known (Value itself is capped). Not shown to the model.
    public int? ValueLength { get; init; }

    public bool IsSecure => Role == "AXSecureTextField" || Subrole == "AXSecureTextField";
    public bool IsTextInput => TextInputRoles.Contains(Role) || Subrole == "AXSearchField";
    public static readonly IReadOnlySet<string> TextInputRoles = new HashSet<string>
        { "AXTextField", "AXTextArea", "AXSecureTextField", "AXComboBox", "AXSearchField" };
}

/// Everything the model is told about the screen at one moment.
public sealed record ScreenObservation
{
    /// Friendly name of the front app ("Google Chrome", "File Explorer").
    public required string AppName { get; init; }
    /// Lowercase executable name without ".exe" ("chrome", "explorer"): the Windows stand-in for a bundle id.
    public string? AppId { get; init; }
    public int Pid { get; init; }
    public string? WindowTitle { get; init; }
    public required Canvas Canvas { get; init; }
    public IReadOnlyList<UIElementInfo> Elements { get; init; } = [];
    /// Mouse position in screen pixels.
    public PointD Cursor { get; init; }
    /// JPEG rendered at exactly Canvas.Size, when requested and available.
    public byte[]? ScreenshotJpeg { get; init; }
    public IReadOnlyList<string> RunningApps { get; init; } = [];
    public bool Truncated { get; init; }
    /// False when the window can't be read (for example, it runs as administrator and Glide doesn't).
    public bool AccessibilityAvailable { get; init; } = true;
    public bool ScreenRecordingAvailable { get; init; } = true;
    public int CaptureMilliseconds { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.Now;

    public UIElementInfo? FocusedElement => Elements.FirstOrDefault(e => e.Focused);
}

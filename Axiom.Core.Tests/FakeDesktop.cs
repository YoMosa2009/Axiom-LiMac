using Axiom.Core.ComputerUse;
using Malx_AI.ComputerUse;

/// <summary>A desktop that records what would have been sent to it.</summary>
internal sealed class FakeDesktop : IDesktop
{
    public static DesktopWindow Editor => Window(10, "gedit", "Untitled - Text Editor", 500);
    public static DesktopWindow Terminal => Window(20, "xterm", "user@host", 600);

    public static DesktopWindow Window(int id, string program, string title, int process, Area? bounds = null)
        => new(id, title, AppCatalog.Display(program), process, bounds ?? new Area(0, 0, 800, 600)) { Names = [program] };

    public List<DesktopWindow> Open { get; } = [];
    public List<string> Sent { get; } = [];
    public FocusKind FocusNow { get; set; } = FocusKind.Normal;
    public List<ScreenControl> ControlsNow { get; } = [];
    public List<InstalledApp> Installed { get; } = [];
    public (int X, int Y) At { get; private set; }
    public Func<int, int, DesktopWindow?>? Hit { get; set; }
    public Action? Typed { get; set; }
    public string? Missing { get; set; }

    public bool IsAvailable => true;
    public string Status => "fake";
    public bool IsMac { get; init; }
    public string? Prepare() => Missing;
    public IReadOnlyList<DesktopWindow> Windows() => Open.ToList();
    public DesktopWindow? FrontWindow() => Front != null ? Front() : Open.FirstOrDefault(w => !w.Minimized);
    /// <summary>What is in front, where a test says so.</summary>
    public Func<DesktopWindow?>? Front { get; set; }
    public DesktopWindow? WindowAt(int x, int y) => Hit != null ? Hit(x, y) : Open.FirstOrDefault(w => !w.Minimized && w.Bounds.Contains(x, y));
    public Area MonitorOf(DesktopWindow? window) => new(0, 0, 800, 600);
    public Picture? Grab(Area area) => new(area.Width, area.Height, new byte[area.Width * area.Height * 4]);
    public Picture? GrabWindow(DesktopWindow window) => Grab(window.Bounds);
    public (int X, int Y) Cursor() => At;
    public bool MoveCursor(int x, int y, bool buttonHeld = false) { At = (x, y); return true; }
    public bool Button(MouseButton button, bool down) { Sent.Add($"{button} {(down ? "down" : "up")} {At.X},{At.Y}"); return true; }
    public void Wheel(int dx, int dy) => Sent.Add($"wheel {dx},{dy}");
    public bool Key(string key, bool down) { Sent.Add($"key {key} {(down ? "down" : "up")}"); return true; }
    public bool TypeCharacter(int rune) { Sent.Add("char " + char.ConvertFromUtf32(rune)); Typed?.Invoke(); return true; }
    public bool Activate(DesktopWindow window) { Open.Remove(window); Open.Insert(0, window); return true; }
    public IReadOnlyList<ScreenControl> Controls(DesktopWindow window) => ControlsNow;
    public FocusKind Focus(DesktopWindow window) => FocusNow;
    public bool Invoke(ScreenControl control) { Sent.Add("invoke " + control.Name); return true; }
    public bool PressesByName { get; init; }
    public string? PressByName(ScreenControl control) { Sent.Add("press " + control.Name); return null; }
    public string? Refusal(bool pointer) => pointer && PressesByName ? "No positions here." : null;
    /// <summary>Like Chromium's fields on Linux: no program can set their text.</summary>
    public bool OnlyTyping { get; init; }
    public bool SetValue(ScreenControl control, string value) { if (OnlyTyping) return false; Sent.Add($"set {control.Name}={value}"); return true; }
    public Func<ScreenControl, bool>? TakesFocus { get; set; }
    public bool FocusOn(ScreenControl control) => TakesFocus?.Invoke(control) == true;
    /// <summary>How much of a text can be typed before the next call.</summary>
    public int? Portion { get; init; }
    public int PrepareTyping(string text) { if (Portion is not { } part) return text.Length; Sent.Add("prepare " + text); return Math.Min(part, text.Length); }
    public IReadOnlyList<InstalledApp> Apps() => Installed;
    public bool Launch(InstalledApp app) { Sent.Add("launch " + app.Name); Open.Insert(0, Window(30, app.Command[0], app.Name, 700)); return true; }
    public void Hide(nint ownWindow) { }
    public void ClickThrough(nint ownWindow) { }
    public bool ExcludeFromCapture(nint ownWindow) => false;
}

internal sealed class FakeViews : IComputerUseViews, IComputerUsePanel, IComputerUsePointer
{
    public List<string> Log { get; } = [];
    public List<string> Asked { get; } = [];
    public bool Allow { get; set; } = true;
    public ComputerUseMode Chosen { get; private set; }
    public bool Closed { get; private set; }

    public IComputerUsePanel CreatePanel() => this;
    public IComputerUsePointer CreatePointer() => this;
    public IComputerUseGlow? CreateGlow() => null;

    public ComputerUseMode Mode { set => Chosen = value; }
#pragma warning disable CS0067
    public event Action<ComputerUseMode>? ModeChanged;
    public event Action<string>? UserMessageSubmitted;
#pragma warning restore CS0067
    public event Action? StopRequested;
    public void PressStop() => StopRequested?.Invoke();

    public bool IsVisible { get; private set; }
    public nint Handle => 0;
    public void Show() => IsVisible = true;
    public void Hide() => IsVisible = false;
    public void Close() => Closed = true;
    public bool VoiceMode => false;
    public void Say(string text) { }
    public void SetStatus(string status) { }
    public void AppendUserMessage(string text) { }
    public void AppendLog(string line) => Log.Add(line);
    public void BeginWait(string label) { }
    public void EndWait() { }
    public void AppendThought(string text) { }
    public void AppendReply(string text) { }
    public void AppendAction(string label, string detail) { }
    public Task<bool> RequestPermissionAsync(string explanation) { Asked.Add(explanation); return Task.FromResult(Allow); }
    public Task<bool> RequestRecoveryAsync(string reason, CancellationToken token) => Task.FromResult(false);
    public void ClearPermission() { }
    public void PlaceAt(int x, int y) { }
}

internal sealed class FakeEncoder : ICaptureEncoder
{
    public byte[] Encode(Picture picture, int width, int height, long quality) => [0xFF, 0xD8, 0xFF];
    public byte[] Png(Picture picture, int width, int height) => [0x89, 0x50, 0x4E, 0x47];
}

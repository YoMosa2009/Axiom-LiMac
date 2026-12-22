using System.Text.Json;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>
/// Whether the desktop should remember the permission, and the token it gave for that. The token is no password, but it
/// skips the dialog, so it is kept in Axiom's data folder, readable by this user only, and the user can remove it.
/// Off unless the user turns it on.
/// </summary>
public sealed class WaylandPermission(string folder)
{
    private sealed record Saved(bool Remember, string? Token);

    private readonly string _file = Path.Combine(folder, "wayland-permission.json");
    private readonly object _gate = new();

    private Saved Read()
    {
        try { return JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file)) ?? new(false, null); }
        // Unreadable is the same as not remembered: the dialog comes again.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(false, null); }
    }

    private void Write(Saved saved)
    {
        try
        {
            if (saved is { Remember: false, Token: null })
            {
                File.Delete(_file);
                return;
            }
            Directory.CreateDirectory(folder);
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                File.Delete(_file);
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            using var writer = new StreamWriter(_file, options);
            writer.Write(JsonSerializer.Serialize(saved));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public bool Remember
    {
        get { lock (_gate) return Read().Remember; }
        // Turning it off also throws the token away.
        set { lock (_gate) Write(new(value, value ? Read().Token : null)); }
    }

    /// <summary>True while a token is kept that lets the next session start without the dialog.</summary>
    public bool IsRemembered { get { lock (_gate) return Read().Token != null; } }

    public void Forget() { lock (_gate) Write(Read() with { Token = null }); }

    /// <summary>A token works once, so taking it removes it; the session gives the next one.</summary>
    internal string? Take()
    {
        lock (_gate)
        {
            Saved saved = Read();
            if (saved.Token != null)
                Write(saved with { Token = null });
            return saved.Remember ? saved.Token : null;
        }
    }

    internal void Keep(string? token)
    {
        lock (_gate)
        {
            if (Read().Remember)
                Write(new(true, token));
        }
    }
}

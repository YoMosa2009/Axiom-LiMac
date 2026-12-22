using System.Text.Json;
using Axiom.Core.Platform;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>
/// Whether the desktop should remember the permission, and the token it gave for that. The token skips the dialog, so it
/// is kept where the API keys are: in the system's key store, and only in memory when there is none. The file says no
/// more than what the user chose. Off unless the user turns it on.
/// </summary>
public sealed class WaylandPermission(string folder, ISecretStore secrets)
{
    internal const string SecretName = "wayland-screen-sharing";

    private sealed record Choice(bool Remember, bool Kept);

    private readonly string _file = Path.Combine(folder, "wayland-permission.json");
    private readonly object _gate = new();

    private Choice Read()
    {
        try { return JsonSerializer.Deserialize<Choice>(File.ReadAllText(_file)) ?? new(false, false); }
        // Unreadable is the same as not remembered: the dialog comes again.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(false, false); }
    }

    private void Write(Choice choice)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(_file, JsonSerializer.Serialize(choice));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public bool Remember
    {
        get { lock (_gate) return Read().Remember; }
        // Turning it off also throws the token away.
        set
        {
            lock (_gate)
                Write(Read() with { Remember = value });
            if (!value)
                Forget();
        }
    }

    /// <summary>True while a token is kept that lets the next session start without the dialog.</summary>
    public bool IsRemembered { get { lock (_gate) return Read().Kept; } }

    public void Forget()
    {
        lock (_gate)
            Write(Read() with { Kept = false });
        // The key store may take a while or ask for its password, and this comes from a click.
        Forgotten = Task.Run(() =>
        {
            lock (_gate)
            {
                if (!Read().Kept)
                    secrets.Save(SecretName, "");
            }
        });
    }

    internal Task Forgotten { get; private set; } = Task.CompletedTask;

    /// <summary>A token works once, so taking it removes it; the session gives the next one.</summary>
    internal string? Take()
    {
        lock (_gate)
        {
            Choice choice = Read();
            if (!choice.Kept)
                return null;
            string? token = secrets.Load(SecretName);
            secrets.Save(SecretName, "");
            Write(choice with { Kept = false });
            return choice.Remember ? token : null;
        }
    }

    internal void Keep(string? token)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(token) || !Read().Remember)
                return;
            secrets.Save(SecretName, token);
            Write(new(true, true));
        }
    }
}

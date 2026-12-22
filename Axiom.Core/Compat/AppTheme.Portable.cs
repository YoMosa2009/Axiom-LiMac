namespace Malx_AI;

public static partial class AppTheme
{
    /// <summary>Makes a palette active. The desktop app repaints itself from <see cref="Changed"/>.</summary>
    public static void Apply(string? themeId)
    {
        _current = Resolve(themeId);
        Changed?.Invoke(null, EventArgs.Empty);
    }
}

using Malx_AI;

namespace Axiom.Core.Updates;

/// <summary>Where this copy of Axiom is installed: the Axiom.app bundle on a Mac, the program folder on Linux.</summary>
internal sealed record PortInstall(string Root, string Runtime, Version Version)
{
    public bool IsMac => Runtime.StartsWith("osx", StringComparison.Ordinal);
    public string Executable => IsMac ? "Contents/MacOS/Axiom" : "Axiom";
    public string Manifest => (IsMac ? "Contents/Resources/" : string.Empty) + UpdateApplyService.UpdateManifestFileName;
    public string Parent => Path.GetDirectoryName(Root) ?? "/";

    /// <summary>The program files are in Contents/Resources/app on a Mac: only signed programs may lie beside the main one.</summary>
    public static PortInstall Find(string programFolder, string runtime, Version version)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programFolder));
        if (runtime.StartsWith("osx", StringComparison.Ordinal))
            root = Path.GetFullPath(Path.Combine(root, "..", "..", ".."));
        return new(root, runtime, UpdateReleaseParser.NormalizeVersion(version));
    }

    /// <summary>Why this copy cannot replace itself, in words for the user; null when it can.</summary>
    public string? Problem()
    {
        if (Root.Contains("/AppTranslocation/", StringComparison.Ordinal))
            return "macOS is running Axiom from a temporary place that cannot be changed. Close Axiom, move it to the Applications folder in Finder, and open it from there. After that it can update itself.";
        if (!File.Exists(Path.Combine(Root, Manifest)))
            return "This copy of Axiom was not installed from a release package, so it cannot update itself.";
        if (!CanChange(Parent) || !CanChange(Root))
            return $"Axiom is installed in {Parent}, where you have no permission to change files. Move Axiom to a folder of your own, " + (IsMac ? "such as Applications in your home folder" : "for example with its install.sh") + ", and it can update itself.";
        return null;
    }

    private static bool CanChange(string folder)
    {
        string probe = Path.Combine(folder, $".axiom-probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

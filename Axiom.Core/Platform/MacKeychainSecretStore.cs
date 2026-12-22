using System.Diagnostics;
using System.Text;

namespace Axiom.Core.Platform;

/// <summary>
/// Secrets in the user's login keychain, through macOS's own "security" tool. A keychain item belongs to the program that
/// made it, down to the exact build when that build has no paid Apple certificate. If Axiom made the items itself, macOS
/// would ask for the user's password after every update. Any program of this user can read them, as with DPAPI on Windows
/// and the keyring on Linux.
/// </summary>
internal sealed class MacKeychainSecretStore : SystemSecretStore
{
    private const string Tool = "/usr/bin/security", Service = "Axiom", Mark = "axiom1:";
    private const int NotFound = 44;
    /// <summary>The tool cuts longer lines without a word.</summary>
    private const int LongestLine = 4000;

    protected override string StoreName => "your Mac's keychain";

    protected override void SaveCore(string name, string value)
    {
        // Through the input, because every program can see another one's arguments. As base64, because the tool prints
        // anything but plain letters in a different form.
        string line = $"add-generic-password -U -s {Service} -a {Checked(name)} -w {Mark}{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}\n";
        if (line.Length > LongestLine)
            throw new SecretStoreException("The value is too long for the Mac keychain.");
        Run(line, "-i");
        // In this mode the tool reports success even when the command failed.
        if (LoadCore(name) != value)
            throw new SecretStoreException("The Mac keychain did not keep the value.");
    }

    protected override string? LoadCore(string name)
    {
        (int code, string output) = Run(null, "find-generic-password", "-s", Service, "-a", Checked(name), "-w");
        if (code == NotFound)
            return null;
        if (code != 0)
            throw new SecretStoreException($"The Mac keychain refused the request (code {code}).");
        try
        {
            return output.StartsWith(Mark, StringComparison.Ordinal) ? Encoding.UTF8.GetString(Convert.FromBase64String(output[Mark.Length..].Trim())) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    protected override void DeleteCore(string name)
    {
        int code = Run(null, "delete-generic-password", "-s", Service, "-a", Checked(name)).Code;
        if (code is not (0 or NotFound))
            throw new SecretStoreException($"The Mac keychain refused the request (code {code}).");
    }

    /// <summary>The name becomes part of a command line.</summary>
    private static string Checked(string name) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.') ? name : throw new ArgumentException("Not a valid secret name.", nameof(name));

    private static (int Code, string Output) Run(string? input, params string[] arguments)
    {
        var start = new ProcessStartInfo(Tool) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        try
        {
            using Process process = Process.Start(start)!;
            Task<string> output = process.StandardOutput.ReadToEndAsync(), errors = process.StandardError.ReadToEndAsync();
            process.StandardInput.Write(input);
            process.StandardInput.Close();
            // Long, because macOS may be asking the user to unlock the keychain.
            if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
            {
                process.Kill();
                throw new SecretStoreException("The Mac keychain did not answer.");
            }
            _ = errors.Result;
            return (process.ExitCode, output.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or AggregateException)
        {
            throw new SecretStoreException("The Mac keychain is not available.");
        }
    }
}

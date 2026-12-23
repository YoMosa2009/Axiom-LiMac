using System.Diagnostics;
using Axiom.Core.ComputerUse;
using Axiom.Core.ComputerUse.X11;
using Axiom.Core.Platform;
using Axiom.Core.Tests;
using Malx_AI.ComputerUse;
using Xunit;

/// <summary>
/// Computer Use with a real window of GTK 3, GTK 4 or Qt: only where scripts/limac/programs-test.sh asks for it, because it
/// moves the pointer and types.
/// </summary>
public class RealToolkitTests(ITestOutputHelper output)
{
    [Fact]
    public async Task FindsTheControlsAndUsesThem()
    {
        string? command = Environment.GetEnvironmentVariable("AXIOM_TOOLKIT");
        Assert.SkipWhen(string.IsNullOrEmpty(command), "Only with AXIOM_TOOLKIT, on a test desktop.");
        CancellationToken token = TestContext.Current.CancellationToken;
        string folder = TestSetup.NewFolder(), notes = Path.Combine(folder, "notes.txt");
        File.WriteAllText(Path.Combine(folder, "accessibility-used"), "");
        await AccessibilitySwitch.AtStart(folder);
        string[] parts = command!.Split(' ');
        using Process program = Process.Start(new ProcessStartInfo(parts[0], string.Join(' ', parts.Skip(1)) + " " + notes))!;
        IDesktop desktop = SystemDesktop.Create(new MemorySecretStore("Test."));
        try
        {
            DesktopWindow? window = null;
            IReadOnlyList<ScreenControl> controls = [];
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(30) && !controls.Any(c => c.Name == "Add note"); await Task.Delay(500, token))
            {
                window = desktop.Windows().FirstOrDefault(w => w.Title.StartsWith("Harbour ", StringComparison.Ordinal));
                controls = window == null ? [] : desktop.Controls(window);
            }
            output.WriteLine($"{desktop.Status} {window}");
            if (desktop.IsMac)
                output.WriteLine($"Permissions: {desktop.Prepare() ?? "given"}. Windows: " + string.Join("; ", desktop.Windows()));
            foreach (ScreenControl control in controls)
                output.WriteLine(control.ToString());
            Assert.NotNull(window);
            var input = new DesktopInput(desktop);
            bool front = input.Activate(window.Id);
            if (desktop is Axiom.Core.ComputerUse.Mac.MacDesktop mac)
            {
                using var accessibility = new Axiom.Core.ComputerUse.Mac.MacAccessibility(window.ProcessId);
                output.WriteLine($"front process {mac.FrontProcess()}, the window's {window.ProcessId}, which says {accessibility.IsFront}");
            }
            output.WriteLine($"front: {desktop.FrontWindow()}");
            Assert.True(front);
            ScreenControl Named(string role, string name) => Assert.Single(controls, c => c.Role == role && c.Name == name && c.Showing);
            void Click(ScreenControl control) => input.Click(control.Bounds.X + control.Bounds.Width / 2, control.Bounds.Y + control.Bounds.Height / 2);

            Click(Named("Edit", "City"));
            await Task.Delay(500, token);
            await input.TypeAsync("Tromsø 東京", token);
            Click(Named("CheckBox", "Keep it"));
            await Task.Delay(500, token);
            Click(Named("Button", "Add note"));
            await Until(1);
            controls = desktop.Controls(window);
            Assert.Equal("Tromsø 東京", Named("Edit", "City").Value);

            // As the agent's browser tool does it: without the pointer.
            Assert.True(desktop.Invoke(Named("Button", "Add note")));
            await Until(2);
            Assert.All(File.ReadAllLines(notes), line => Assert.Equal("Tromsø 東京|kept", line));
            await Task.Delay(2500, token); // For the script's picture.

            async Task Until(int lines)
            {
                for (int i = 0; i < 30 && (!File.Exists(notes) || File.ReadAllLines(notes).Length < lines); i++)
                    await Task.Delay(100, token);
                string[] now = File.Exists(notes) ? File.ReadAllLines(notes) : [];
                output.WriteLine("notes: " + string.Join(" / ", now));
                Assert.Equal(lines, now.Length);
            }
        }
        finally
        {
            desktop.Finish();
            AccessibilitySwitch.AtExit();
            program.Kill();
        }
    }
}

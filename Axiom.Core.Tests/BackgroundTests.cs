using Axiom.Core.Platform;
using Xunit;

namespace Axiom.Core.Tests;

public sealed class BackgroundTests
{
    [Fact]
    public async Task ASecondCopyBringsTheFirstForwardEachTime()
    {
        string folder = TestSetup.NewFolder();
        SecondCopy.AskToShow(folder); // Left over from before: not a reason to come forward now.
        int shown = 0;
        SecondCopy.Watch(folder, () => Interlocked.Increment(ref shown));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(0, shown);

        for (int i = 1; i <= 2; i++)
        {
            SecondCopy.AskToShow(folder);
            for (int wait = 0; wait < 100 && (shown < i || File.Exists(Path.Combine(folder, "show-window"))); wait++)
                await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.Equal(i, shown);
        }
    }

    [Fact]
    public void OnlyTheIconOfThisProcessIsAWayBack()
    {
        // What dbus-send prints: GNOME's extension lists the name, KDE adds the object's path.
        string gnome = "   variant       array [\n         string \"org.kde.StatusNotifierItem-4242-0\"\n      ]\n";
        string kde = "   variant       array [\n         string \"org.kde.StatusNotifierItem-4242-1/StatusNotifierItem\"\n      ]\n";
        Assert.True(TrayHost.Lists(gnome, 4242));
        Assert.True(TrayHost.Lists(kde, 4242));
        Assert.False(TrayHost.Lists(gnome, 424)); // Another process whose number this one begins.
        Assert.False(TrayHost.Lists(gnome, 7));
        Assert.False(TrayHost.Lists("   variant       array [\n      ]\n", 4242)); // A tray without items.
        Assert.False(TrayHost.Lists(null, 4242)); // No answer at all.
    }

    [Fact]
    public async Task AClickOnANotificationIsReported()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "notify-send is the Linux way.");
        string folder = TestSetup.NewFolder(), tool = Path.Combine(folder, "notify-send");
        // Stands in for the real one: says what it was asked, then that the user clicked.
        await File.WriteAllTextAsync(tool, $"#!/bin/sh\n[ \"$1\" = --help ] && echo '  --action=NAME' && exit\nprintf '%s|' \"$@\" > '{folder}/asked'\necho default\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string? path = Environment.GetEnvironmentVariable("PATH");
        var clicked = new TaskCompletionSource();
        try
        {
            Environment.SetEnvironmentVariable("PATH", folder + ":" + path);
            Assert.True(new LinuxNotifier().Notify("--title", "a; b $(c)", clicked.SetResult));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
        await clicked.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("--app-name=Axiom|--action=default=Open|--|--title|a; b $(c)|", await File.ReadAllTextAsync(Path.Combine(folder, "asked"), TestContext.Current.CancellationToken));
    }
}

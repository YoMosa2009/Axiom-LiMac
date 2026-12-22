using Axiom.Core.ComputerUse;
using Axiom.Core.ComputerUse.Wayland;
using Axiom.Core.Platform;
using Tmds.DBus.Protocol;
using Xunit;

/// <summary>
/// Against the real desktop this runs in, only when scripts/limac/portal-test.sh asks: AXIOM_PORTAL_TEST=probe reads what
/// the portals offer and shows no dialog; =share also asks for the screen, takes one picture and moves the pointer.
/// Meant for a throwaway desktop on a build server.
/// </summary>
public class WaylandLiveTests(ITestOutputHelper output)
{
    private static string Mode => Environment.GetEnvironmentVariable("AXIOM_PORTAL_TEST") ?? "";

    [Fact]
    public async Task WhatThePortalsOffer()
    {
        Assert.SkipUnless(Mode is "probe" or "share", "Only from scripts/limac/portal-test.sh.");
        await using PortalSession portal = await PortalSession.ConnectAsync(DBusAddress.Session!, null);
        PortalSupport support = await portal.ProbeAsync();
        output.WriteLine($"{Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")}: {support}");
        Assert.True(support.ScreenCast > 0, "No screen sharing portal.");
    }

    [Fact]
    public async Task SharingAsTheUserWouldGetsAPicture()
    {
        Assert.SkipUnless(Mode == "share", "Only from scripts/limac/portal-test.sh share.");
        var desktop = (WaylandDesktop)WaylandDesktop.Open(new MemorySecretStore("Test."));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // Somebody, or the script's permission, has to answer.
        try
        {
            string? why = await desktop.PrepareAsync(limit.Token);
            output.WriteLine(why ?? "Sharing started.");
            Assert.Null(why);
            Area screen = desktop.MonitorOf(null);
            Picture picture = desktop.Grab(screen)!;
            output.WriteLine($"Screen {screen}; picture {picture.Width}x{picture.Height}.");
            Assert.Equal(screen.Width, picture.Width);
            Assert.Contains(picture.Bgra.Where((_, at) => at % 4 != 3), value => value != 0);
            output.WriteLine("Windows: " + string.Join("; ", desktop.Windows().Select(window => window.Title)));
            if (desktop.Refusal(pointer: true) is { } noPointer)
                output.WriteLine(noPointer);
            else
                Assert.True(desktop.MoveCursor(screen.X + screen.Width / 2, screen.Y + screen.Height / 2));
        }
        finally
        {
            desktop.Finish();
        }
    }
}

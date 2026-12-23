using Axiom.Core.ComputerUse;
using Axiom.Core.ComputerUse.Wayland;
using Axiom.Core.ComputerUse.X11;
using Xunit;
using Kind = Axiom.Core.ComputerUse.X11.AtSpi.StageKind;

/// <summary>Which points of the screen surely belong to the window in front on GNOME.</summary>
public class FrontPlaceTests
{
    private const int Editor = 4_200_001, Other = 4_200_002, Shell = 4_200_003;
    private static readonly AtSpi.StagePart Desk = new(Kind.Background, new Area(0, 0, 1920, 1080)), Bar = new(Kind.Shell, new Area(0, 0, 1920, 32));

    private static AtSpi.TopLevel Frame(string title, int process, int width, int height, bool active = false)
        => new(title + process, process == Shell ? "gnome-shell" : "app", title, process, active, true) { Size = (width, height) };

    private static AtSpi.StagePart Drawn(int x, int y, int width, int height) => new(Kind.Window, new Area(x, y, width, height));

    // The parts are given bottom to top, as the shell lists them; its bar lies over the windows.
    private static FrontPlace? Place(AtSpi.TopLevel mine, AtSpi.TopLevel[] others, params AtSpi.StagePart[] windows)
        => FrontPlace.Find(new DesktopWindow(1, mine.Title, "app", mine.ProcessId, default), mine, [mine, .. others], [Desk, .. windows, Bar]);

    /// <summary>Chromium at first does not say that its window is active.</summary>
    /// <param name="keyboard">The program with the keyboard; 0: none says so.</param>
    [Theory]
    [InlineData(Other, "Page")]
    [InlineData(0, null)]
    [InlineData(Editor, null)] // The keyboard is in one window and another is on top.
    [InlineData(Other, null, "unlisted")] // A program that says nothing about itself lies over it and may have the keyboard.
    [InlineData(Other, null, "both")] // Two programs say they have the keyboard.
    [InlineData(Other, null, "no answer")]
    [InlineData(Other, null, "twin")] // Two windows of the size of the one on top.
    [InlineData(Other, null, "second window")] // Which of its windows has the keyboard is not known.
    [InlineData(Other, "Page", "hidden bubble")] // Listed as showing, without a name, but not drawn.
    [InlineData(Other, null, "drawn bubble")]
    [InlineData(Other, null, "bubble without size")]
    [InlineData(Other, null, "not raised")] // A setting of GNOME: the window with the keyboard may lie below.
    [InlineData(Other, null, "shell")]
    public void AWindowThatDoesNotSayItIsActiveNeedsTwoOtherSigns(int keyboard, string? expected, string but = "")
    {
        List<AtSpi.TopLevel> frames = [Frame("Notes", Editor, 700, 500), Frame("Page", Other, 600, 400), Frame("Main stage", Shell, 99, 56)];
        List<AtSpi.StagePart> stage = [Desk, Drawn(100, 100, 700, 500), Drawn(300, 200, 600, 400), Bar];
        switch (but)
        {
            case "unlisted": stage.Insert(3, Drawn(350, 250, 500, 300)); break;
            case "twin": frames.Add(Frame("Letter", 4_200_004, 600, 400)); break;
            case "hidden bubble": frames.Add(Frame("", Other, 414, 88) with { Title = "" }); break;
            case "drawn bubble": frames.Add(Frame("", Other, 414, 88) with { Title = "" }); stage.Insert(1, Drawn(900, 700, 414, 88)); break;
            case "bubble without size": frames.Add(Frame("", Other, 0, 0) with { Title = "" }); break;
            case "second window": frames.Add(Frame("Page 2", Other, 800, 300)); break;
        }
        var windows = new AtSpiWindows(() => frames, (process, _) => process == keyboard || but == "both" && process == Editor || but == "shell" && process == Shell ? true
                : but == "no answer" && process == Editor ? null : false,
            () => false, () => false, _ => stage, () => but != "not raised");
        Assert.Equal(but == "shell" ? "Main stage" : expected, windows.Front()?.Title);
        if (expected != null)
            Assert.Equal((expected, null), (windows.At(600, 400)?.Title, windows.At(150, 150)?.Title));
    }

    [Fact]
    public void AWindowIsFoundByItsSize()
    {
        FrontPlace place = Place(Frame("Notes", Editor, 700, 500), [], Drawn(100, 100, 900, 800), Drawn(300, 200, 700, 500))!;
        Assert.True(place.Has(600, 400));
        Assert.False(place.Has(150, 850)); // The other window.
        Assert.False(place.Has(1500, 900)); // The desktop.
        Assert.False(place.Has(600, 10)); // The bar.
    }

    [Fact]
    public void OfTwoWindowsOfOneSizeTheUpperIsInFront()
    {
        FrontPlace place = Place(Frame("Notes", Editor, 700, 500), [Frame("Letter", Other, 700, 500)], Drawn(300, 200, 700, 500), Drawn(350, 250, 700, 500))!;
        Assert.True(place.Has(700, 500));
        Assert.True(place.Has(1040, 740));
        Assert.False(place.Has(310, 210));
    }

    [Fact]
    public void WhatLiesOverItTakesTheClick()
    {
        // A window that always stays on top, of a program that says nothing about itself.
        FrontPlace place = Place(Frame("Notes", Editor, 900, 700), [], Drawn(200, 200, 900, 700), Drawn(500, 400, 300, 200))!;
        Assert.False(place.Has(600, 500));
        Assert.True(place.Has(400, 500));
        // So does a notification or dialog of the shell.
        AtSpi.TopLevel mine = Frame("Notes", Editor, 900, 700);
        place = FrontPlace.Find(new DesktopWindow(1, "Notes", "app", Editor, default), mine, [mine], [Desk, Drawn(200, 200, 900, 700), Bar, new(Kind.Shell, new Area(700, 40, 400, 200))])!;
        Assert.False(place.Has(800, 230));
        Assert.True(place.Has(800, 300));
    }

    [Fact]
    public void ItsOwnMenuMayBeClicked()
    {
        AtSpi.StagePart window = Drawn(200, 200, 900, 700), menu = Drawn(300, 300, 260, 340);
        Assert.True(Place(Frame("Notes", Editor, 900, 700), [Frame("", Editor, 260, 340)], window, menu)!.Has(430, 470));
        Assert.False(Place(Frame("Notes", Editor, 900, 700), [Frame("", Other, 260, 340)], window, menu)!.Has(430, 470)); // Another program's.
        // Which of two is the menu cannot be told.
        Assert.False(Place(Frame("Notes", Editor, 900, 700), [Frame("", Editor, 260, 340)], window, menu, Drawn(320, 320, 260, 340))!.Has(430, 470));
    }

    [Fact]
    public void AtTheRimAClickMayGoThroughTheShadow()
    {
        AtSpi.TopLevel notes = Frame("Notes", Editor, 752, 569);
        Assert.True(Place(notes, [], Drawn(584, 275, 752, 569))!.Has(590, 500)); // Only the desktop below.
        FrontPlace over = Place(notes, [], Drawn(100, 100, 1500, 900), Drawn(584, 275, 752, 569))!;
        Assert.False(over.Has(590, 500));
        Assert.False(over.Has(1330, 500));
        Assert.False(over.Has(900, 280));
        Assert.True(over.Has(900, 500));
    }

    [Fact]
    public void AMaximisedWindowHasNoShadow()
    {
        FrontPlace place = Place(Frame("Notes", Editor, 1920, 1048), [], Drawn(0, 32, 1920, 1048), Drawn(0, 32, 1920, 1048))!;
        Assert.True(place.Has(1915, 600));
        Assert.True(place.Has(3, 1078));
        Assert.True(place.Has(900, 33));
        Assert.False(place.Has(900, 31));
    }

    [Fact]
    public void ASizeWithoutTheShadowHasToFitOnlyOneWindow()
    {
        AtSpi.TopLevel files = Frame("Home", Editor, 700, 517); // GTK 4
        Assert.True(Place(files, [], Drawn(584, 275, 752, 569))!.Has(900, 500));
        Assert.Null(Place(files, [], Drawn(584, 275, 752, 569), Drawn(100, 100, 760, 580)));
        Assert.Null(Place(files, [], Drawn(584, 275, 600, 569)));
        Assert.Null(Place(files, [], Drawn(584, 275, 1000, 800)));
    }

    [Fact]
    public void WithoutASizeOrAStageThereIsNoPlace()
    {
        Assert.Null(Place(Frame("Notes", Editor, 0, 0), [], Drawn(300, 200, 700, 500)));
        Assert.Null(Place(Frame("Notes", Editor, 700, 500), []));
    }

    private static AtSpiWindows Windows(IReadOnlyList<AtSpi.StagePart>? stage, bool raises = true, bool locked = false, bool? overview = false, bool active = true, bool focus = true)
        => new(() => [Frame("Notes", Editor, 700, 500, active), Frame("Main stage", Shell, 1920, 1080)],
            (process, _) => process == Editor && focus, () => locked, () => overview, process => process == Shell ? stage : null, () => raises);

    [Fact]
    public void OnlyTheWindowSurelyInFrontIsFoundAtAPoint()
    {
        AtSpi.StagePart[] stage = [Desk, Drawn(300, 200, 700, 500), Bar];
        AtSpiWindows windows = Windows(stage);
        Assert.True(windows.Points);
        Assert.False(windows.Positions);
        Assert.Equal("Notes", windows.At(600, 400)?.Title);
        Assert.Null(windows.WhyNotAt(600, 400));
        Assert.Null(windows.At(1500, 900));
        Assert.Contains("only the window in front", windows.WhyNotAt(1500, 900));

        foreach (AtSpiWindows none in new[] { Windows(null), Windows(stage, raises: false), Windows(stage, locked: true), Windows(stage, overview: true),
            Windows(stage, overview: null), Windows(stage, active: false, focus: false), Windows(stage, focus: false) })
        {
            Assert.False(none.Points);
            Assert.Null(none.At(600, 400));
        }
    }
}

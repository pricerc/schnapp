namespace Schnapp.Client.Core.Tests;

using Schnapp.Client.Core.Capture;

using FluentAssertions;

public class CaptureExclusionTests
{
    [Fact]
    public void Empty_rules_do_not_exclude()
    {
        var window = Window("Spotify", "Song — Artist");

        CaptureExclusion.IsExcluded(window, null, null, out var reason).Should().BeFalse();
        reason.Should().BeNull();
        CaptureExclusion.EligibleWindowId(window, null, null).Should().Be(42);
    }

    [Fact]
    public void Program_match_ignores_case_and_exe()
    {
        var window = Window("Spotify", "Daily Mix");

        CaptureExclusion.IsExcluded(
            window,
            new[] { "  spotify.exe  " },
            null,
            out var reason).Should().BeTrue();
        reason.Should().Be("Skipped window snapshot; spotify is excluded.");
        CaptureExclusion.EligibleWindowId(window, new[] { "Spotify.exe" }, null).Should().BeNull();
    }

    [Fact]
    public void Program_match_accepts_any_candidate_name()
    {
        var window = new FocusedWindow
        {
            Id = 7,
            DisplayProgram = "Spotify",
            ProgramNames = new List<string> { "Spotify", "spotify" },
            Title = "Daily Mix"
        };

        CaptureExclusion.IsExcluded(window, new[] { "spotify" }, null, out _).Should().BeTrue();
    }

    [Fact]
    public void Program_match_is_exact()
    {
        var window = Window("Code", "schnapp — Visual Studio Code");

        CaptureExclusion.IsExcluded(window, new[] { "spotify" }, null, out _).Should().BeFalse();
        CaptureExclusion.IsExcluded(window, new[] { "ode" }, null, out _).Should().BeFalse();
    }

    [Fact]
    public void Title_phrase_is_a_case_insensitive_substring()
    {
        var window = Window("chrome", "Album — Song - Spotify");

        CaptureExclusion.IsExcluded(window, null, new[] { "spotify" }, out var reason).Should().BeTrue();
        reason.Should().Be("Skipped window snapshot; title contains \"spotify\".");
    }

    [Fact]
    public void Empty_title_does_not_match_a_title_rule()
    {
        var window = Window("Notes", "   ");

        CaptureExclusion.IsExcluded(window, null, new[] { "notes" }, out _).Should().BeFalse();
    }

    [Fact]
    public void Program_rule_wins_when_both_match()
    {
        var window = Window("Spotify", "Spotify");

        CaptureExclusion.IsExcluded(
            window,
            new[] { "Spotify" },
            new[] { "Spotify" },
            out var reason).Should().BeTrue();
        reason.Should().Be("Skipped window snapshot; Spotify is excluded.");
    }

    [Fact]
    public void Normalize_drops_blanks_and_duplicate_programs()
    {
        var programs = CaptureExclusion.NormalizePrograms(new[] { " Spotify.exe ", "", "spotify", "Code" });
        programs.Should().Equal("Spotify", "Code");

        var titles = CaptureExclusion.NormalizeTitles(new[] { "  mixer  ", "Mixer", " " });
        titles.Should().Equal("mixer");
    }

    [Fact]
    public void Suppress_clears_only_an_excluded_window_target()
    {
        var captureWindow = true;
        var excluded = CaptureExclusion.TrySuppressWindowTarget(
            Window("Spotify", "Mix"),
            new[] { "Spotify" },
            null,
            ref captureWindow,
            out var reason);

        excluded.Should().BeTrue();
        captureWindow.Should().BeFalse();
        reason.Should().Contain("Spotify");

        captureWindow = true;
        CaptureExclusion.TrySuppressWindowTarget(
            Window("Code", "schnapp"),
            new[] { "Spotify" },
            null,
            ref captureWindow,
            out _).Should().BeFalse();
        captureWindow.Should().BeTrue();

        captureWindow = true;
        CaptureExclusion.TrySuppressWindowTarget(
            null,
            new[] { "Spotify" },
            null,
            ref captureWindow,
            out _).Should().BeFalse();
        captureWindow.Should().BeTrue();
    }

    private static FocusedWindow Window(string program, string title) => new()
    {
        Id = 42,
        DisplayProgram = program,
        ProgramNames = new List<string> { program },
        Title = title
    };
}

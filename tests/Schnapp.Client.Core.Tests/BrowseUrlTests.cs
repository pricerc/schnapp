namespace Schnapp.Client.Core.Tests;

using FluentAssertions;

using Schnapp.Client.Core.Config;

using Xunit;

public class BrowseUrlTests
{
    [Fact]
    public void Uses_explicit_web_url()
    {
        var s = new ClientSettings
        {
            ApiBaseUrl = "http://10.10.1.200:5080",
            WebUrl = "https://schnapp.example/",
        };

        s.BrowseUrl().Should().Be("https://schnapp.example/");
    }

    [Fact]
    public void Default_api_port_opens_web_ui_port()
    {
        var s = new ClientSettings { ApiBaseUrl = "http://10.10.1.200:5080" };

        s.BrowseUrl().Should().Be("http://10.10.1.200:5081");
    }

    [Fact]
    public void Trailing_slash_on_api_url_is_not_kept_on_the_origin()
    {
        var s = new ClientSettings { ApiBaseUrl = "http://127.0.0.1:5080/" };

        s.BrowseUrl().Should().Be("http://127.0.0.1:5081");
    }

    [Fact]
    public void Non_default_api_port_stays_unchanged()
    {
        var s = new ClientSettings { ApiBaseUrl = "http://10.10.1.200:6080" };

        s.BrowseUrl().Should().Be("http://10.10.1.200:6080");
    }

    [Fact]
    public void Blank_web_url_falls_through_to_the_api_derivation()
    {
        var s = new ClientSettings
        {
            ApiBaseUrl = "https://10.10.1.200:5080",
            WebUrl = "  ",
        };

        s.BrowseUrl().Should().Be("https://10.10.1.200:5081");
    }
}

using Xunit;
using Aronia.DevTools.Core;

namespace DevTools.Host.Tests;

public sealed class ConsentTests
{
    private static readonly Operation Write = new("entries.update", "", Effect.Write, []);

    [Theory]
    [InlineData("development", "http://localhost:5180/", Consent.Enter)]
    [InlineData("test", "http://127.0.0.1:5180/", Consent.Enter)]
    [InlineData("development", "http://[::1]:5180/", Consent.Enter)]
    [InlineData("development", "https://dev.example.com/", Consent.Click)]
    [InlineData("staging", "http://localhost:5180/", Consent.Click)]
    [InlineData("staging", "https://staging.example.com/", Consent.Click)]
    [InlineData("production", "https://admin.example.com/", Consent.Name)]
    [InlineData("production", "http://localhost:5180/", Consent.Name)]
    [InlineData("", "http://localhost:5180/", Consent.Name)]
    [InlineData("sandbox", "http://localhost:5180/", Consent.Name)]
    [InlineData("Development", "http://localhost:5180/", Consent.Name)]
    public void The_host_s_kind_and_address_decide(string kind, string address, Consent consent) =>
        Assert.Equal(consent, Consents.For(kind, new Uri(address), Write));

    [Fact]
    public void No_key_agrees_to_a_deletion_on_this_machine()
    {
        var here = new Uri("http://localhost:5180/");
        Assert.Equal(Consent.Click, Consents.For("development", here, Write with { Effect = Effect.Publish, Destructive = true }));
        Assert.Equal(Consent.Click, Consents.For("development", here, Write with { Effect = Effect.Destructive }));
        Assert.Equal(Consent.Enter, Consents.For("development", here, Write with { Effect = Effect.Publish }));
    }

    [Theory]
    [InlineData("sync.pull", Consent.Click)]
    [InlineData("sync.push", Consent.Click)]
    [InlineData("environment.adopt", Consent.Click)]
    [InlineData("sync.fetchFiles", Consent.Enter)]
    public void Enter_agrees_to_fetching_files_and_not_to_a_sync_or_an_adoption(string name, Consent here)
    {
        var operation = Write with { Name = name };
        Assert.Equal(here, Consents.For("development", new Uri("http://localhost:5180/"), operation));
        Assert.Equal(here, Consents.For("test", new Uri("http://127.0.0.1:5180/"), operation));
        Assert.Equal(Consent.Click, Consents.For("staging", new Uri("https://staging.example.com/"), operation));
        Assert.Equal(Consent.Name, Consents.For("production", new Uri("https://admin.example.com/"), operation));
    }

    [Theory]
    [InlineData("development", "http://localhost:5180/", Consent.Click)]
    [InlineData("test", "http://127.0.0.1:5180/", Consent.Click)]
    [InlineData("development", "http://[::1]:5180/", Consent.Click)]
    [InlineData("development", "https://dev.example.com/", Consent.Click)]
    [InlineData("staging", "http://localhost:5180/", Consent.Click)]
    [InlineData("staging", "https://staging.example.com/", Consent.Click)]
    [InlineData("production", "https://admin.example.com/", Consent.Name)]
    [InlineData("production", "http://localhost:5180/", Consent.Name)]
    [InlineData("sandbox", "http://localhost:5180/", Consent.Name)]
    public void A_call_that_deletes_takes_a_click_and_never_less_than_its_host_asks(string kind, string address, Consent consent) =>
        Assert.Equal(consent, Consents.For(kind, new Uri(address), Write, deletes: true));
}

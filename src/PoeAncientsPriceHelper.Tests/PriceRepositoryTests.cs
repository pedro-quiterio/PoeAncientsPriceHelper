using System.IO;
using System.Net;
using System.Net.Http;
using PoeAncientsPriceHelper;

namespace PoeAncientsPriceHelper.Tests;

public class PriceRepositoryTests
{
    // Real API shape: items[] has id+name, lines[] has id+primaryValue, core.rates.exalted
    private const string FakeApiResponse = """
        {
          "items": [
            { "id": "chilling-flux",            "name": "Chilling Flux" },
            { "id": "support-scattering-flame",  "name": "Support: Scattering Flame" }
          ],
          "lines": [
            { "id": "chilling-flux",           "primaryValue": 0.5 },
            { "id": "support-scattering-flame", "primaryValue": 1.2 }
          ],
          "core": { "primary": "divine", "rates": { "exalted": 80.0 } }
        }
        """;

    // Hardcore shape: core.primary == "exalted", so primaryValue is in exalted and rates carries
    // "divine" (divines per exalted) instead of "exalted".
    private const string FakeHardcoreResponse = """
        {
          "items": [
            { "id": "orb-of-alchemy", "name": "Orb of Alchemy" },
            { "id": "divine-orb",     "name": "Divine Orb" }
          ],
          "lines": [
            { "id": "orb-of-alchemy", "primaryValue": 1.13 },
            { "id": "divine-orb",     "primaryValue": 67.51 }
          ],
          "core": { "primary": "exalted", "rates": { "divine": 0.01481, "chaos": 0.2785 } }
        }
        """;

    private static AppConfig DefaultConfig(string tempDir) => new()
    {
        LeagueName = "Test League",
        CustomPricesPath = Path.Combine(tempDir, "custom_prices.json")
    };

    [Fact]
    public async Task FetchPopulatesDict_WithNormalizedKeys()
    {
        using var http = FakeHttp(FakeApiResponse);
        using var dir = new TempDir();
        var repo = new PriceRepository(http);
        await repo.InitialFetchAsync(DefaultConfig(dir.Path));

        Assert.True(repo.Prices.ContainsKey("chilling flux"));
        Assert.True(repo.Prices.ContainsKey("support scattering flame"));
        Assert.Equal("Chilling Flux", repo.Prices["chilling flux"].DisplayName);   // poe.ninja spelling, for the overlay (#76)
        Assert.Equal(0.5m, repo.Prices["chilling flux"].DivineValue);
        Assert.Equal(40.0m, repo.Prices["chilling flux"].ExaltedValue); // 0.5 * 80
    }

    // poe.ninja lists the Sagas under Ritual, among Omens that never appear in the panel (#79).
    [Fact]
    public async Task RitualCategory_KeepsOnlyTheSagas()
    {
        const string ritual = """
            {
              "items": [
                { "id": "medveds-saga",   "name": "Medved's Saga" },
                { "id": "omen-of-chance", "name": "Omen of Chance" }
              ],
              "lines": [
                { "id": "medveds-saga",   "primaryValue": 0.1439 },
                { "id": "omen-of-chance", "primaryValue": 0.02 }
              ],
              "core": { "primary": "divine", "rates": { "exalted": 80.0 } }
            }
            """;
        const string empty = """{"items":[],"lines":[],"core":{"rates":{"exalted":80}}}""";
        using var http = new HttpClient(new PerUrlHandler(url => url.Contains("type=Ritual") ? ritual : empty));
        using var dir = new TempDir();
        var repo = new PriceRepository(http);
        await repo.InitialFetchAsync(DefaultConfig(dir.Path));

        var only = Assert.Single(repo.Prices);
        Assert.Equal("medved s saga", only.Key);
        Assert.Equal(0.1439m, only.Value.DivineValue);
    }

    private sealed class PerUrlHandler(Func<string, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request.RequestUri!.ToString()))
            });
    }

    [Fact]
    public async Task ExaltedPrimary_DenominatesInExalted_NotDivine()
    {
        using var http = FakeHttp(FakeHardcoreResponse);
        using var dir = new TempDir();
        var repo = new PriceRepository(http);
        await repo.InitialFetchAsync(DefaultConfig(dir.Path));

        // 1.13 exalted → ExaltedValue 1.1, DivineValue 1.13*0.01481 < 1 ⇒ shown with the exalted icon.
        var alch = repo.Prices["orb of alchemy"];
        Assert.Equal(1.1m, alch.ExaltedValue);
        Assert.True(alch.DivineValue < 1m, $"expected <1 divine, got {alch.DivineValue}");

        // Pricey item still resolves to >=1 divine ⇒ shown with the divine icon.
        Assert.True(repo.Prices["divine orb"].DivineValue >= 0.99m);
    }

    [Fact]
    public async Task CustomOverride_ReplacesPoENinjaEntry()
    {
        using var http = FakeHttp(FakeApiResponse);
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "custom_prices.json"),
            """{"chilling flux":{"divineValue":2.0,"exaltedValue":160.0}}""");

        var repo = new PriceRepository(http);
        await repo.InitialFetchAsync(DefaultConfig(dir.Path));

        Assert.Equal(2.0m, repo.Prices["chilling flux"].DivineValue);
    }

    [Fact]
    public async Task CustomOverride_InsertsNewEntry()
    {
        using var http = FakeHttp("""{"items":[],"lines":[],"core":{"rates":{"exalted":80}}}""");
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "custom_prices.json"),
            """{"support scattering flame":{"divineValue":1.5,"exaltedValue":120.0}}""");

        var repo = new PriceRepository(http);
        await repo.InitialFetchAsync(DefaultConfig(dir.Path));

        Assert.True(repo.Prices.ContainsKey("support scattering flame"));
        Assert.Equal(1.5m, repo.Prices["support scattering flame"].DivineValue);
    }

    [Fact]
    public async Task MissingCustomFile_IsIgnoredSilently()
    {
        using var http = FakeHttp(FakeApiResponse);
        var config = new AppConfig
        {
            LeagueName = "Test League",
            CustomPricesPath = "/nonexistent/path/custom_prices.json"
        };
        var repo = new PriceRepository(http);
        await repo.InitialFetchAsync(config);
        Assert.True(repo.Prices.ContainsKey("chilling flux"));
    }

    // The league name (e.g. the "HC Conquerors of Wraeclast" Hardcore variant) is used verbatim — URL-escaped —
    // as poe.ninja's API league param, and slugged into the Referer.
    [Theory]
    [InlineData("Conquerors of Wraeclast", "league=Conquerors%20of%20Wraeclast&", "/economy/conquerorsofwraeclast/")]
    [InlineData("HC Conquerors of Wraeclast", "league=HC%20Conquerors%20of%20Wraeclast&", "/economy/hcconquerorsofwraeclast/")]
    [InlineData("Standard", "league=Standard&", "/economy/standard/")]
    public async Task LeagueName_DrivesApiParamAndReferer(string league, string expectedParam, string expectedSlug)
    {
        var handler = new CapturingFakeHttpHandler(FakeApiResponse);
        using var http = new HttpClient(handler);
        using var dir = new TempDir();
        var config = DefaultConfig(dir.Path);
        config.LeagueName = league;

        await new PriceRepository(http).InitialFetchAsync(config);

        Assert.All(handler.Urls, u => Assert.Contains(expectedParam, u));
        // Referer's trailing segment is the per-type slug; assert only the league-slug segment.
        Assert.All(handler.Referers, r => Assert.Contains(expectedSlug, r));
    }

    // Items that appear on poe.ninja but have no trading data come back with primaryValue: null.
    // They should be stored with HasMarketData: false so the overlay can show "no info" rather
    // than hiding the row entirely — the user should know the item was recognised.
    [Fact]
    public async Task NullPrimaryValue_SetsHasMarketDataFalse()
    {
        const string response = """
            {
              "items": [
                { "id": "chilling-flux", "name": "Chilling Flux" },
                { "id": "mystery-item",  "name": "Mystery Item" }
              ],
              "lines": [
                { "id": "chilling-flux", "primaryValue": 0.5 },
                { "id": "mystery-item",  "primaryValue": null }
              ],
              "core": { "primary": "divine", "rates": { "exalted": 80.0 } }
            }
            """;

        using var http = FakeHttp(response);
        using var dir = new TempDir();
        var repo = new PriceRepository(http);
        await repo.InitialFetchAsync(DefaultConfig(dir.Path));

        Assert.True(repo.Prices.ContainsKey("mystery item"));
        var entry = repo.Prices["mystery item"];
        Assert.False(entry.HasMarketData);
        Assert.Equal(0m, entry.DivineValue);
        Assert.Equal(0m, entry.ExaltedValue);

        // The item with real data is unaffected.
        Assert.True(repo.Prices["chilling flux"].HasMarketData);
    }

    // custom_prices.json keys are run through NameNormalizer so users can write display names
    // ("Chilling Flux") instead of pre-normalised keys ("chilling flux") without breaking lookups.
    [Fact]
    public async Task CustomOverride_AcceptsUnnormalizedKey()
    {
        using var http = FakeHttp(FakeApiResponse);
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "custom_prices.json"),
            """{"Chilling Flux":{"divineValue":3.0,"exaltedValue":240.0}}""");

        var repo = new PriceRepository(http);
        await repo.InitialFetchAsync(DefaultConfig(dir.Path));

        Assert.Equal(3.0m, repo.Prices["chilling flux"].DivineValue);
    }

    // Malformed custom_prices.json must not crash the app — the error is logged and the
    // poe.ninja prices are kept as-is.
    [Fact]
    public async Task CustomOverride_MalformedJson_IsIgnoredSilently()
    {
        using var http = FakeHttp(FakeApiResponse);
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "custom_prices.json"), "{ not valid json !!!");

        var repo = new PriceRepository(http);
        await repo.InitialFetchAsync(DefaultConfig(dir.Path));

        // poe.ninja data survives the bad override file.
        Assert.True(repo.Prices.ContainsKey("chilling flux"));
        Assert.Equal(0.5m, repo.Prices["chilling flux"].DivineValue);
    }

    // A response missing the `core` block (e.g. an API change or truncation) must not throw.
    // With no core, `primary` falls back to "divine", so divinePerPrimary is 1 and the price is
    // taken verbatim from primaryValue — the item is still usable, not zeroed or dropped.
    [Fact]
    public async Task MissingCoreBlock_FallsBackToDivinePrimary()
    {
        const string response = """
            {
              "items": [{ "id": "chilling-flux", "name": "Chilling Flux" }],
              "lines": [{ "id": "chilling-flux", "primaryValue": 0.5 }]
            }
            """;

        using var http = FakeHttp(response);
        using var dir = new TempDir();
        var repo = new PriceRepository(http);
        var ex = await Record.ExceptionAsync(() => repo.InitialFetchAsync(DefaultConfig(dir.Path)));
        Assert.Null(ex);

        // Core absent → primary defaults to "divine" → DivineValue == primaryValue.
        Assert.True(repo.Prices.ContainsKey("chilling flux"));
        Assert.Equal(0.5m, repo.Prices["chilling flux"].DivineValue);
    }

    [Theory]
    [InlineData("Support: Scattering Flame", "support scattering flame")]
    [InlineData("CHILLING FLUX", "chilling flux")]
    [InlineData("  Grip's Edge  ", "grip s edge")]
    [InlineData("Rune-of-Aldur", "rune of aldur")]
    public void NormalizeName_ProducesConsistentKey(string input, string expected)
    {
        Assert.Equal(expected, NameNormalizer.Normalize(input));
    }

    private static HttpClient FakeHttp(string responseJson)
    {
        var handler = new FakeHttpMessageHandler(responseJson);
        return new HttpClient(handler);
    }
}

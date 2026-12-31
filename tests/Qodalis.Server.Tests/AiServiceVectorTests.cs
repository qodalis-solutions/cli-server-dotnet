using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Ai;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The vectors of section 4.8 (<c>instructions</c>) and section 4.4 (<c>capabilities</c>) of the shared vectors file.</summary>
public sealed class AiServiceVectorTests
{
    public static IEnumerable<object[]> InstructionCases() => AiVectors.Root["instructions"]!["cases"]!.AsArray().Select(c => new object[] { c!["name"]!.GetValue<string>() });

    public static IEnumerable<object[]> CapabilityCases() => AiVectors.Root["capabilities"]!["cases"]!.AsArray().Select(c => new object[] { c!["name"]!.GetValue<string>() });

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    [Theory]
    [MemberData(nameof(InstructionCases))]
    public void The_instructions_of_a_vector_input_are_the_text_of_the_vector_exactly(string name)
    {
        var c = AiVectors.Root["instructions"]!["cases"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!;
        var input = c["input"]!;
        var context = input["context"];
        var page = context?["page"];
        var text = AiInstructions.Build(new AiInstructionsInput
        {
            Server = new AiServerInfo(Str(input["server"]!["name"])!, Str(input["server"]!["version"]) ?? "", [.. input["server"]!["plugins"]!.AsArray().Select(p => p!.GetValue<string>())]),
            PersonName = Str(input["person"]!["name"])!, PersonLanguage = Str(input["person"]!["language"])!,
            Route = Str(context?["route"]),
            Page = page is null ? null : new AiPageContext { Plugin = Str(page["plugin"])!, Kind = Str(page["kind"]), Id = Str(page["id"]), Title = Str(page["title"]) },
            Extra = Str(input["extra"]) ?? "",
            ToolAreas = Str(input["toolAreas"]),
            Guide = input["guide"] is { } g ? (Str(g["topic"])!, Str(g["text"])!) : null,
        });
        Assert.Equal(c["text"]!.GetValue<string>(), text);
    }

    [Theory]
    [MemberData(nameof(CapabilityCases))]
    public async Task The_capabilities_of_a_vector_case_are_what_the_settings_and_the_provider_say(string name)
    {
        var c = AiVectors.Root["capabilities"]!["cases"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!;
        var settings = c["settings"]!;
        AiCapabilities Caps(JsonNode m) => AiTestHelpers.Caps(x => { x.Images = m["images"]!.GetValue<bool>(); x.ContextWindow = 1000; x.MaxOutput = 100; });
        var providers = new AiProviders();
        if (settings["provider"]!.GetValue<bool>()) providers.Register(new ListingProvider([.. c["providerModels"]!.AsArray().Select(m => new AiModelInfo { Id = m!["id"]!.GetValue<string>(), Capabilities = Caps(m) })]));
        var current = new AiSettings
        {
            Connection = settings["connection"]!.GetValue<bool>() ? "main" : "", Model = settings["model"]!.GetValue<string>(), SmallModel = settings["smallModel"]!.GetValue<string>(),
            Models = [.. c["manual"]!.AsArray().Select(m => new AiModelInfo { Id = m!["id"]!.GetValue<string>(), Capabilities = Caps(m), Listed = "manual" })],
        };
        var completion = new AiCompletion(() => new AiMemoryStore(), providers, () => current, () => current.Connection.Length > 0 ? AiTestHelpers.Connection() : null);
        await completion.RefreshAsync();
        var got = completion.Capabilities(c["ask"]!.GetValue<string>());
        var expect = c["expect"];
        if (expect is null) Assert.Null(got);
        else if (Str(expect) == "unknown") Assert.Equal(AiJson.Serialize(AiCompletion.UnknownCapabilities()), AiJson.Serialize(got));
        else Assert.Equal(expect["images"]!.GetValue<bool>(), got!.Images);
    }

    private sealed class ListingProvider(IReadOnlyList<AiModelInfo> models) : IQdAiProvider
    {
        public string Type => "test";
        public string Title => "Listing";
        public string ConnectionType => "ai-test";

        public Task<IReadOnlyList<AiModelInfo>> ModelsAsync(Qodalis.Server.Abstractions.Connections.QdResolvedConnection connection, CancellationToken cancellationToken = default) => Task.FromResult(models);

        public IAsyncEnumerable<AiChatEvent> ChatAsync(AiChatRequest request, Qodalis.Server.Abstractions.Connections.QdResolvedConnection connection, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}

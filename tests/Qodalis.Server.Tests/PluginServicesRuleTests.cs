using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugins;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The one rule for sharing a service as a plugin: the same in <see cref="QdPluginServices"/>, in a context the loader made and in one made without the loader.</summary>
public class PluginServicesRuleTests
{
    private static QdPluginContext Context(string id, QdBuilder builder) =>
        new(id, "pkg." + id, "1.0.0", builder, NullLogger.Instance, Path.GetTempPath(), Path.GetTempPath(), null!, _ => null!);

    [Fact]
    public void A_plugin_may_always_replace_its_own_service_even_one_it_did_not_declare_replaceable()
    {
        var services = new QdPluginServices();
        Assert.Null(services.Provide("a", "x", "1"));
        Assert.Null(services.Provide("a", "x", "2"));
        Assert.Equal("2", services.Get<string>("x"));
    }

    [Fact]
    public void A_plugin_may_not_replace_the_service_of_another_plugin_or_of_the_host_unless_it_was_declared_replaceable()
    {
        var services = new QdPluginServices();
        services.Provide("a", "fixed", "1");
        services.Provide("a", "open", "1", replaceable: true);
        services.Set("hosted", "h");
        var refusedPlugin = Assert.Throws<InvalidOperationException>(() => services.Provide("b", "fixed", "2"));
        Assert.Equal("the plugin \"b\" cannot provide the service \"fixed\": it is already provided by the plugin \"a\"", refusedPlugin.Message);
        var refusedHost = Assert.Throws<InvalidOperationException>(() => services.Provide("b", "hosted", "2"));
        Assert.Equal("the plugin \"b\" cannot provide the service \"hosted\": it is already provided by the host", refusedHost.Message);
        Assert.Equal("a", services.Provide("b", "open", "2"));
        Assert.Equal(["1", "h", "2"], [services.Get<string>("fixed")!, services.Get<string>("hosted")!, services.Get<string>("open")!]);
        // `b` replaced it without declaring it replaceable: a third plugin cannot, `b` can
        Assert.Throws<InvalidOperationException>(() => services.Provide("c", "open", "3"));
        Assert.Null(services.Provide("b", "open", "4"));
    }

    [Fact]
    public void What_the_host_sets_afterwards_belongs_to_the_host_and_no_plugin_replaces_it()
    {
        var services = new QdPluginServices();
        services.Provide("a", "x", "1", replaceable: true);
        services.Set("x", "host");
        Assert.Throws<InvalidOperationException>(() => services.Provide("b", "x", "2"));
        Assert.Throws<InvalidOperationException>(() => services.Provide("a", "x", "3"));
        Assert.Equal("host", services.Get<string>("x"));
    }

    [Fact]
    public void A_context_made_without_the_loader_follows_the_same_rule_as_one_the_loader_made()
    {
        var builder = new QdBuilder(new ServiceCollection());
        var first = Context("first", builder);
        var second = Context("second", builder);
        first.Provide("shared.fixed", "1");
        first.Provide("shared.open", "1", replaceable: true);
        first.Provide("shared.fixed", "again");
        var refused = Assert.Throws<InvalidOperationException>(() => second.Provide("shared.fixed", "2"));
        Assert.Contains("already provided by the plugin \"first\"", refused.Message);
        second.Provide("shared.open", "2");
        Assert.Equal(["again", "2"], [builder.PluginServices.Get<string>("shared.fixed")!, builder.PluginServices.Get<string>("shared.open")!]);
        builder.PluginServices.Set("hosted", "h");
        Assert.Contains("already provided by the host", Assert.Throws<InvalidOperationException>(() => first.Provide("hosted", "x")).Message);
    }
}

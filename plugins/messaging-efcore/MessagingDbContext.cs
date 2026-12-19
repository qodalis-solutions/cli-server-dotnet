using Microsoft.EntityFrameworkCore;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Messaging.EfCore;

/// <summary>The messaging plugin's own EF Core context (<c>AddMessagingEfCore(o =&gt; o.UseNpgsql(...))</c>).</summary>
public class MessagingDbContext : DbContext
{
    private readonly QcliEfTables _tables;

    public MessagingDbContext(DbContextOptions<MessagingDbContext> options) : base(options)
    {
        _tables = QcliEfTables.Of(options);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyQcliMessaging(_tables.Table, _tables.Schema, MessagingModelBuilderExtensions.CaseSensitiveCollationFor(Database.ProviderName));
}

/// <summary>The messaging tables as part of another model: a host such as RateBell maps them into its own <c>DbContext</c> and creates them in its own EF migrations.</summary>
public static class MessagingModelBuilderExtensions
{
    public const string Messages = "Messages", Events = "MessageEvents", Recipients = "MessageRecipients", Templates = "MessageTemplates", Suppressions = "MessageSuppressions",
        Providers = "MessageProviders", Capture = "MessageCapture", Attachments = "MessageAttachments";

    /// <summary>The collation for the provider the model is built for, found from the annotations its conventions set (SQL Server, MySQL); <c>null</c> elsewhere.</summary>
    public static string? DetectCollation(ModelBuilder modelBuilder)
    {
        var names = modelBuilder.Model.GetAnnotations().Select(a => a.Name).ToList();
        if (names.Any(n => n.StartsWith("SqlServer:", StringComparison.OrdinalIgnoreCase))) return "Latin1_General_100_BIN2_UTF8";
        if (names.Any(n => n.StartsWith("MySql:", StringComparison.OrdinalIgnoreCase) || n.StartsWith("MySQL:", StringComparison.OrdinalIgnoreCase))) return "utf8mb4_bin";
        return null;
    }

    /// <summary>Compares a column case-sensitively; MySQL's EF providers need their own calls (Oracle's ignores <c>UseCollation</c>).</summary>
    internal static void CaseSensitive(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<string> property, int length, string? collation)
    {
        if (collation == null) return;
        property.UseCollation(collation);
        if (!collation.StartsWith("utf8", StringComparison.OrdinalIgnoreCase)) return;
        var oracle = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => x.GetName().Name == "MySql.EntityFrameworkCore")
            ?.GetType("MySql.EntityFrameworkCore.Extensions.MySQLPropertyBuilderExtensions");
        foreach (var (name, value) in new[] { ("ForMySQLHasCharset", "utf8mb4"), ("ForMySQLHasCollation", collation) })
            oracle?.GetMethod(name, [typeof(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder), typeof(string)])?.Invoke(null, [property, value]);
    }

    /// <summary>The base names of every table.</summary>
    public static readonly IReadOnlyList<string> TableBaseNames = [Messages, Events, Recipients, Templates, Suppressions, Providers, Capture, Attachments];

    /// <summary>A binary (case-sensitive) collation for addresses and keys on SQL Server and MySQL/MariaDB; <c>null</c> where comparisons are case-sensitive already.</summary>
    public static string? CaseSensitiveCollationFor(string? providerName) => providerName switch
    {
        not null when providerName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) => "Latin1_General_100_BIN2_UTF8",
        not null when providerName.Contains("MySql", StringComparison.OrdinalIgnoreCase) => "utf8mb4_bin",
        _ => null,
    };

    /// <summary>
    /// Adds the messaging tables (<c>QcliMessages</c>, <c>QcliMessageEvents</c>, … unless <paramref name="table"/> names them) to
    /// <paramref name="modelBuilder"/>; call it from the host's <c>OnModelCreating</c>, and give the store the same names
    /// (<c>AddMessagingEfCore&lt;THostContext&gt;(o =&gt; o.TablePrefix = …)</c>).
    /// </summary>
    /// <param name="modelBuilder">The host's model builder.</param>
    /// <param name="table">Base name → table name (default <c>Qcli</c> + base name).</param>
    /// <param name="schema">The tables' schema.</param>
    /// <param name="caseSensitiveCollation">The collation of the key and address columns, compared case-sensitively (see <see cref="CaseSensitiveCollationFor"/>).</param>
    public static ModelBuilder ApplyQcliMessaging(this ModelBuilder modelBuilder, Func<string, string>? table = null, string? schema = null, string? caseSensitiveCollation = null)
    {
        caseSensitiveCollation ??= DetectCollation(modelBuilder);
        string Name(string baseName) => table?.Invoke(baseName) ?? "Qcli" + baseName;

        modelBuilder.Entity<MessageEntity>(e =>
        {
            e.ToTable(Name(Messages), schema);
            e.HasKey(m => m.Id);
            // the same key within 24 hours returns the first message; providers allow several NULLs (SQL Server gets the filter from EF)
            e.HasIndex(m => m.IdempotencyKey).IsUnique();
            e.HasIndex(m => new { m.Status, m.NextAttemptAt });
            e.HasIndex(m => m.CreatedAt);
            e.HasIndex(m => new { m.Provider, m.ProviderMessageId });
            e.HasIndex(m => m.Template);
            e.Property(m => m.Id).HasMaxLength(64);
            e.Property(m => m.Channel).HasMaxLength(16);
            e.Property(m => m.UserId).HasMaxLength(128);
            e.Property(m => m.Subject).HasMaxLength(500);
            e.Property(m => m.Template).HasMaxLength(200);
            e.Property(m => m.Language).HasMaxLength(35);
            e.Property(m => m.Category).HasMaxLength(16);
            e.Property(m => m.Priority).HasMaxLength(16);
            CaseSensitive(e.Property(m => m.IdempotencyKey), 200, caseSensitiveCollation);
            e.Property(m => m.IdempotencyKey).HasMaxLength(200);
            e.Property(m => m.ClaimToken).HasMaxLength(64);
            e.Property(m => m.ProviderForced).HasMaxLength(64);
            e.Property(m => m.Provider).HasMaxLength(64);
            e.Property(m => m.ProviderMessageId).HasMaxLength(200);
            e.Property(m => m.Status).HasMaxLength(16);
            e.Property(m => m.Error).HasMaxLength(2000);
            e.Property(m => m.CreatedBy).HasMaxLength(256);
        });
        modelBuilder.Entity<MessageEventEntity>(e =>
        {
            e.ToTable(Name(Events), schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.MessageId);
            e.Property(x => x.MessageId).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.Detail).HasMaxLength(2000);
        });
        modelBuilder.Entity<MessageRecipientEntity>(e =>
        {
            e.ToTable(Name(Recipients), schema);
            e.HasKey(r => new { r.MessageId, r.Address });
            e.HasIndex(r => new { r.Channel, r.Address });
            e.Property(r => r.MessageId).HasMaxLength(64);
            e.Property(r => r.Address).HasMaxLength(320);
            e.Property(r => r.Channel).HasMaxLength(16);
        });
        modelBuilder.Entity<MessageTemplateEntity>(e =>
        {
            e.ToTable(Name(Templates), schema);
            e.HasKey(t => new { t.Key, t.Channel, t.Language });
            e.Property(t => t.Key).HasMaxLength(200);
            e.Property(t => t.Channel).HasMaxLength(16);
            e.Property(t => t.Language).HasMaxLength(35);
            e.Property(t => t.Subject).HasMaxLength(500);
            e.Property(t => t.UpdatedBy).HasMaxLength(256);
            CaseSensitive(e.Property(t => t.Key), 200, caseSensitiveCollation);
        });
        modelBuilder.Entity<MessageSuppressionEntity>(e =>
        {
            e.ToTable(Name(Suppressions), schema);
            e.HasKey(s => new { s.Channel, s.Address });
            e.Property(s => s.Channel).HasMaxLength(16);
            e.Property(s => s.Address).HasMaxLength(320);
            e.Property(s => s.Reason).HasMaxLength(16);
            e.Property(s => s.Detail).HasMaxLength(500);
            CaseSensitive(e.Property(s => s.Address), 320, caseSensitiveCollation);
        });
        modelBuilder.Entity<MessageProviderEntity>(e =>
        {
            e.ToTable(Name(Providers), schema);
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).HasMaxLength(64);
            e.Property(p => p.Type).HasMaxLength(64);
        });
        modelBuilder.Entity<MessageCaptureEntity>(e =>
        {
            e.ToTable(Name(Capture), schema);
            e.HasKey(c => c.Id);
            e.HasIndex(c => c.CreatedAt);
            e.Property(c => c.Id).HasMaxLength(64);
            e.Property(c => c.MessageId).HasMaxLength(64);
            e.Property(c => c.Channel).HasMaxLength(16);
            e.Property(c => c.Subject).HasMaxLength(500);
        });
        modelBuilder.Entity<MessageAttachmentEntity>(e =>
        {
            e.ToTable(Name(Attachments), schema);
            e.HasKey(a => new { a.OwnerId, a.Position });
            e.Property(a => a.OwnerId).HasMaxLength(64);
            e.Property(a => a.Name).HasMaxLength(200);
            e.Property(a => a.ContentType).HasMaxLength(255);
        });
        return modelBuilder;
    }
}

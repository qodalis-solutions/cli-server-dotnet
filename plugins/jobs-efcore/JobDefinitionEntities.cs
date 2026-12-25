namespace Qodalis.Cli.Plugin.Jobs.EfCore;

// Dates are ISO 8601 UTC text (2026-12-24T10:00:00.000Z) on every provider; the definition is JSON text.

/// <summary>A row of <c>QcliJobDefinitions</c>: a runtime job's current definition with its revision (the optimistic-lock counter) and version.</summary>
internal class JobDefinitionEntity
{
    public string Name { get; set; } = "";
    public string DefinitionJson { get; set; } = "{}";
    public int Revision { get; set; } = 1;
    public int Version { get; set; } = 1;
    public string CreatedAt { get; set; } = "";
    public string? CreatedBy { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string? UpdatedBy { get; set; }
}

/// <summary>A row of <c>QcliJobDefinitionVersions</c>: a saved version of a definition, never changed.</summary>
internal class JobDefinitionVersionEntity
{
    public string Name { get; set; } = "";
    public int Version { get; set; }
    public string DefinitionJson { get; set; } = "{}";
    public string SavedAt { get; set; } = "";
    public string? SavedBy { get; set; }
    public string? Note { get; set; }
}

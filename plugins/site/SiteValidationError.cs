namespace Qodalis.Server.Plugin.Site;

/// <summary>A problem found in a page document. <see cref="Path"/> and <see cref="Code"/> are the contract (the engine's vectors compare them); the message is for people.</summary>
/// <param name="Path">Like <c>blocks[2].children[0].settings.items[1].title</c>; <c>""</c> for the whole document.</param>
/// <param name="BlockId">The id of the block the error is in, when it has a valid one.</param>
public sealed record SiteValidationError(string Path, string? BlockId, string Code, string Message);

/// <summary>The ids that exist in the site, switching on the <c>unknown_*</c> checks.</summary>
public sealed record SiteRefs(IEnumerable<string> MediaIds, IEnumerable<string> FormIds, IEnumerable<string> PageIds);

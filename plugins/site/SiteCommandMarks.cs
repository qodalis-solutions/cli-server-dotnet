using Qodalis.Server.Abstractions;
using Qodalis.Server.Mcp;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The class of each <c>site</c> command for an assistant, as in the shared vectors (<c>toolClasses</c>): a command that only reads is read-only;
/// one that deletes, cannot be undone, publishes or runs code in a visitor's browser is destructive; every other command changes something and carries no mark.
/// A group carries a mark only where all its commands share it.
/// </summary>
internal static class SiteCommandMarks
{
    private static readonly HashSet<string> Read =
    [
        "site_actions_list", "site_actions_recipes", "site_actions_stats", "site_actions_usage", "site_automations_list", "site_block_packs_list",
        "site_blocks_catalog", "site_blocks_list", "site_data_collections", "site_data_rows", "site_data_sets_list", "site_data_sets_show",
        "site_datasets_list", "site_export", "site_flows", "site_flows_list", "site_form_submissions_list", "site_forms_export", "site_forms_list",
        "site_forms_show", "site_forms_submission_show", "site_forms_submissions", "site_info", "site_media_list", "site_media_show",
        "site_media_usage", "site_menus_items_get", "site_menus_list", "site_menus_show", "site_page_get", "site_pages_doc_get", "site_pages_list",
        "site_pages_revisions", "site_pages_show", "site_part_get", "site_parts_doc_get", "site_parts_list", "site_parts_show", "site_parts_usage",
        "site_redirects_list", "site_script_presets_list", "site_scripts_list", "site_scripts_presets", "site_sites_check-address",
        "site_sites_list", "site_sites_show", "site_stats", "site_texts_list", "site_theme_presets", "site_theme_show", "site_themes_download",
        "site_themes_list", "site_themes_preview", "site_themes_show", "site_themes_store", "site_themes_store_list", "site_versions_export",
        "site_versions_list", "site_versions_show",
    ];

    private static readonly HashSet<string> Destructive =
    [
        "site_actions_remove", "site_automations_remove", "site_data_sets_rm", "site_forms_rm", "site_forms_submission_rm", "site_media_rm",
        "site_menus_rm", "site_pages_publish", "site_pages_rm", "site_pages_unpublish", "site_parts_rm", "site_publish", "site_redirects_rm",
        "site_script_set", "site_scripts_add", "site_scripts_enable", "site_scripts_remove", "site_scripts_set", "site_sites_rm", "site_texts_rm",
        "site_themes_rm", "site_themes_trust", "site_versions_activate", "site_versions_rm",
        // commands only this server has (the shared vectors do not list them): removing a menu item cannot be undone
        "site_menus_item_rm",
    ];

    /// <summary>Marks the commands of the tree (root included) by their tool names.</summary>
    public static void Apply(ICliCommandProcessor root)
    {
        void Walk(ICliCommandProcessor p, List<string> path)
        {
            var name = CommandsMcpToolProvider.ToolName(path);
            if (p is CliCommandProcessor c)
            {
                if (Read.Contains(name)) c.ReadOnly = true;
                else if (Destructive.Contains(name)) c.Destructive = true;
            }
            foreach (var child in p.Processors ?? [])
                if (!string.IsNullOrWhiteSpace(child.Command)) Walk(child, [.. path, child.Command]);
        }
        Walk(root, [root.Command]);
    }
}

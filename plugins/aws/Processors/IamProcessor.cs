using System.Globalization;
using Amazon.IdentityManagement;
using Amazon.IdentityManagement.Model;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Plugin.Aws.Services;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Handles the "iam users" command to list all IAM users.
/// </summary>
internal class IamUsersProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "users";

    /// <inheritdoc />
    public override string Description { get; set; } = "List IAM users";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="IamUsersProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the IAM client.</param>
    public IamUsersProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a table User Name, User ID (code), ARN (code), Created (datetime).</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonIdentityManagementServiceClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Listing IAM users ...",
                () => client.ListUsersAsync(new ListUsersRequest(), cancellationToken));
            var users = response.Users ?? [];

            if (users.Count == 0)
            {
                output.Info("No IAM users found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, users,
                users.Select(u => new object?[] { u.UserName, u.UserId, u.Arn, AwsOutput.Date(u.CreateDate) }).ToList(),
                [Col.Text("User Name"), Col.Code("User ID"), Col.Code("ARN"), Col.DateTime("Created")],
                textRows: users.Select(u => new[]
                {
                    u.UserName ?? "(unknown)",
                    u.UserId ?? "(unknown)",
                    u.Arn ?? "(unknown)",
                    AwsOutput.DateText(u.CreateDate, "yyyy-MM-dd"),
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list IAM users: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "iam roles" command to list all IAM roles.
/// </summary>
internal class IamRolesProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "roles";

    /// <inheritdoc />
    public override string Description { get; set; } = "List IAM roles";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="IamRolesProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the IAM client.</param>
    public IamRolesProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a table Role Name, Role ID (code), ARN (code), Created (datetime).</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonIdentityManagementServiceClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Listing IAM roles ...",
                () => client.ListRolesAsync(new ListRolesRequest(), cancellationToken));
            var roles = response.Roles ?? [];

            if (roles.Count == 0)
            {
                output.Info("No IAM roles found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, roles,
                roles.Select(r => new object?[] { r.RoleName, r.RoleId, r.Arn, AwsOutput.Date(r.CreateDate) }).ToList(),
                [Col.Text("Role Name"), Col.Code("Role ID"), Col.Code("ARN"), Col.DateTime("Created")],
                textRows: roles.Select(r => new[]
                {
                    r.RoleName ?? "(unknown)",
                    r.RoleId ?? "(unknown)",
                    r.Arn ?? "(unknown)",
                    AwsOutput.DateText(r.CreateDate, "yyyy-MM-dd"),
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list IAM roles: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "iam policies" command to list customer-managed (local) IAM policies.
/// </summary>
internal class IamPoliciesProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "policies";

    /// <inheritdoc />
    public override string Description { get; set; } = "List IAM policies (local/customer-managed)";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="IamPoliciesProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the IAM client.</param>
    public IamPoliciesProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a table Policy Name, ARN (code), Attachments (number).</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonIdentityManagementServiceClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Listing IAM policies ...",
                () => client.ListPoliciesAsync(new ListPoliciesRequest { Scope = PolicyScopeType.Local }, cancellationToken));
            var policies = response.Policies ?? [];

            if (policies.Count == 0)
            {
                output.Info("No IAM policies found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, policies,
                policies.Select(p => new object?[] { p.PolicyName, p.Arn, p.AttachmentCount }).ToList(),
                [Col.Text("Policy Name"), Col.Code("ARN"), Col.Number("Attachments")],
                textRows: policies.Select(p => new[]
                {
                    p.PolicyName ?? "(unknown)",
                    p.Arn ?? "(unknown)",
                    p.AttachmentCount.ToString(CultureInfo.InvariantCulture),
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list IAM policies: {ex.Message}");
        }
    }
}

/// <summary>
/// Parent processor for IAM commands, aggregating users, roles, and policies sub-commands.
/// </summary>
public class IamProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "iam";

    /// <inheritdoc />
    public override string Description { get; set; } = "AWS IAM operations — users, roles, policies";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="IamProcessor"/> with its sub-command processors.
    /// </summary>
    /// <param name="credentialManager">The credential manager passed to child processors.</param>
    public IamProcessor(AwsCredentialManager credentialManager)
    {
        Processors =
        [
            new IamUsersProcessor(credentialManager),
            new IamRolesProcessor(credentialManager),
            new IamPoliciesProcessor(credentialManager),
        ];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws iam", Description, Processors);
}

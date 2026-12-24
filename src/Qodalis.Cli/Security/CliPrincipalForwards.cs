using System.Runtime.CompilerServices;

// CliPrincipal and CliPermissionMatcher moved to Qodalis.Cli.Abstractions (the caller scope and the plugin actions use them there)
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Security.CliPrincipal))]
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Security.CliPermissionMatcher))]

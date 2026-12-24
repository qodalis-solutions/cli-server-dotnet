using System.Runtime.CompilerServices;

// The output blocks moved to Qodalis.Cli.Abstractions (same namespace, Qodalis.Cli.Models): forwarded so plugins
// compiled against an earlier Qodalis.Cli keep loading.
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Models.CliServerOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Models.TextOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Models.TableOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Models.CliTablePage))]
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Models.ListOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Models.JsonOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Models.KeyValueOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Models.KeyValueEntry))]
// The command response moved with the output blocks (the plugin command executor of the abstractions returns it)
[assembly: TypeForwardedTo(typeof(Qodalis.Cli.Models.CliServerResponse))]

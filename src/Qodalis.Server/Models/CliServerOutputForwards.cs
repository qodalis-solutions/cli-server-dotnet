using System.Runtime.CompilerServices;

// The output blocks moved to Qodalis.Server.Abstractions (same namespace, Qodalis.Server.Models): forwarded so plugins
// compiled against an earlier Qodalis.Server keep loading.
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Models.CliServerOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Models.TextOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Models.TableOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Models.CliTablePage))]
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Models.ListOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Models.JsonOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Models.KeyValueOutput))]
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Models.KeyValueEntry))]
// The command response moved with the output blocks (the plugin command executor of the abstractions returns it)
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Models.CliServerResponse))]

using System.Runtime.CompilerServices;

// QdPrincipal and QdPermissionMatcher moved to Qodalis.Server.Abstractions (the caller scope and the plugin actions use them there)
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Security.QdPrincipal))]
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Security.QdPermissionMatcher))]
// The address guard moved with the guarded HTTP client (the plugin actions use it from the abstractions)
[assembly: TypeForwardedTo(typeof(Qodalis.Server.Security.QdAddressGuard))]

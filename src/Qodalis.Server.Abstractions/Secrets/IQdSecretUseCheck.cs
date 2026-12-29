using Qodalis.Server.Security;

namespace Qodalis.Server.Abstractions.Secrets;

/// <summary>
/// Whether a person may use a named secret (the rules of the vault, in their own view). A flow or a job that is saved and newly reads a secret the saver may not use is refused,
/// so it cannot be used to read what its author could not. A name that is not in the vault (or names an environment record) is judged like a missing one: it answers true.
/// </summary>
public interface IQdSecretUseCheck
{
    bool MayUse(QdPrincipal caller, string name);
}

// SPDX-FileCopyrightText: 2017-2026 TRUMPF Laser SE
//
// SPDX-License-Identifier: MPL-2.0

namespace SAF.Configuration.Secrets;

using SAF.Configuration.Secrets.Contracts;

/// <summary>
/// Remembers the policy <see cref="SecretStoreServiceCollectionExtensions.AddSecretReferencePolicy"/> registered, so
/// resolution can tell when a later <c>Replace</c> or <c>RemoveAll</c> took it away.
/// </summary>
internal sealed class RegisteredSecretReferencePolicy(ISecretReferencePolicy policy)
{
    public ISecretReferencePolicy Policy { get; } = policy;
}

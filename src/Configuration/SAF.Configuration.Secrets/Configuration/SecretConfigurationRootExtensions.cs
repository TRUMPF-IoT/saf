// SPDX-FileCopyrightText: 2017-2026 TRUMPF Laser SE
//
// SPDX-License-Identifier: MPL-2.0

namespace SAF.Configuration.Secrets.Configuration;

using Microsoft.Extensions.Configuration;
using SAF.Configuration.Secrets.Contracts;

/// <summary>
/// Wraps an already built configuration root in one that resolves secret references.
/// </summary>
internal static class SecretConfigurationRootExtensions
{
    /// <summary>
    /// Returns a configuration root that serves <paramref name="inner"/> with every value that is a secret
    /// reference replaced by the resolved secret. Ownership of <paramref name="inner"/> passes to the
    /// returned root: disposing it disposes <paramref name="inner"/>.
    /// </summary>
    /// <remarks>
    /// Unlike <c>AddResolvedSecrets</c>, which has to build a second copy of the sources it resolves
    /// against, this chains the root that already exists - so every file is parsed and watched once.
    /// It needs the composed configuration, which only exists once every source has been built.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="inner"/> already resolves secret references, e.g. through <c>AddResolvedSecrets</c> on a
    /// plugin configuration source, or through a root built that way and chained in with <c>AddConfiguration</c>.
    /// </exception>
    public static IConfigurationRoot ResolveSecrets(
        this IConfigurationRoot inner,
        IServiceProvider? hostServices,
        Action<SecretStoreOptions>? configure = null,
        Action<ISecretStoreBuilder>? configureProviders = null)
    {
        ArgumentNullException.ThrowIfNull(inner);

        // Its values would arrive here already resolved, so this resolver and its policy would never see them.
        if (ResolvesSecrets(inner, new HashSet<IConfiguration>(ReferenceEqualityComparer.Instance)))
        {
            throw new InvalidOperationException(
                "The plugin configuration already resolves secret references, so the values would reach transparent " +
                "resolution already resolved and bypass its secret reference policy. Remove the AddResolvedSecrets " +
                "call, or the root built with it, from the plugin configuration source: " +
                "AddSecretConfigurationResolution resolves every source.");
        }

        return new ConfigurationBuilder()
            .Add(new ChainedConfigurationRootSource(new UnwatchedConfigurationRoot(inner), shouldDisposeRoot: true))
            .Add(new SecretResolvingConfigurationSource(inner, configure, configureProviders, standalone: null, hostServices))
            .Build();
    }

    // Follows roots chained in with AddConfiguration; visited guards against a root that chains itself. A chained
    // section exposes no root to follow.
    internal static bool ResolvesSecrets(IConfiguration configuration, HashSet<IConfiguration> visited)
        => configuration is IConfigurationRoot root
            && visited.Add(root)
            && root.Providers.Any(provider => provider is SecretResolvingConfigurationProvider
                || (provider is ChainedConfigurationProvider chained && ResolvesSecrets(chained.Configuration, visited)));
}

// SPDX-FileCopyrightText: 2017-2026 TRUMPF Laser SE
//
// SPDX-License-Identifier: MPL-2.0

namespace SAF.Configuration.Secrets.Configuration;

using Microsoft.Extensions.Configuration;
using SAF.Configuration.Secrets;
using SAF.Configuration.Secrets.Contracts;

/// <summary>
/// The configuration source that produces a <see cref="SecretResolvingConfigurationProvider"/>. The
/// configuration the provider resolves against is either built from the other sources of the same builder
/// (the <c>AddResolvedSecrets</c> path) or supplied as an already built root (the chained path, see
/// <see cref="SecretConfigurationRootExtensions"/>).
/// </summary>
internal sealed class SecretResolvingConfigurationSource(
    IConfiguration? chainedRoot,
    Action<SecretStoreOptions>? configure,
    Action<ISecretStoreBuilder>? configureProviders,
    StandaloneResolution? standalone,
    IServiceProvider? hostServices) : IConfigurationSource
{
    public SecretResolvingConfigurationSource(
        Action<SecretStoreOptions>? configure,
        Action<ISecretStoreBuilder>? configureProviders,
        StandaloneResolution? standalone,
        IServiceProvider? hostServices)
        : this(chainedRoot: null, configure, configureProviders, standalone, hostServices)
    {
    }

    public IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (chainedRoot is not null)
        {
            // The resolver is the last provider of a configuration built for exactly that purpose.
            return new SecretResolvingConfigurationProvider(
                chainedRoot, isChainedRoot: true, configure, configureProviders, standalone, hostServices);
        }

        ThrowIfNotLast(builder);
        return new SecretResolvingConfigurationProvider(
            BuildInner(builder), isChainedRoot: false, configure, configureProviders, standalone, hostServices);
    }

    // A source after this one answers TryGet first, and a reload can bring a reference into it at any time.
    // A reload cannot fail the host, so that reference would reach the consumer as its literal secret:// token;
    // only the last place keeps every reference resolved.
    private void ThrowIfNotLast(IConfigurationBuilder builder)
    {
        var later = builder.Sources.SkipWhile(source => !ReferenceEquals(source, this)).Skip(1).ToList();
        if (later.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"{string.Join(", ", later.Select(source => source.GetType().Name))} was added after AddResolvedSecrets. " +
            "A source after it answers before it, so a secret reference in it, also one a reload brings in, would " +
            "reach the consumer as its literal token. Add every source before the AddResolvedSecrets call.");
    }

    // The sources are read here, at Build() time, like every other source of the builder.
    private static IConfigurationRoot BuildInner(IConfigurationBuilder builder)
    {
        var innerBuilder = new ConfigurationBuilder();

        // The properties carry the builder's default file provider. Without them a source built here
        // before the outer builder gets to it falls back to FileConfigurationSource.EnsureDefaults(),
        // which creates a PhysicalFileProvider over the base directory - a recursive file watcher that
        // nothing disposes.
        foreach (var property in builder.Properties)
        {
            innerBuilder.Properties[property.Key] = property.Value;
        }

        // AddResolvedSecrets admits one resolving source per builder; skipping by type keeps this one from
        // building itself.
        foreach (var source in builder.Sources.Where(source => source is not SecretResolvingConfigurationSource))
        {
            innerBuilder.Add(source);
        }

        return innerBuilder.Build();
    }
}

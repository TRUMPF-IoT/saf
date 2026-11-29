// SPDX-FileCopyrightText: 2017-2026 TRUMPF Laser SE
//
// SPDX-License-Identifier: MPL-2.0

namespace SAF.Configuration.Secrets.Configuration;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SAF.Configuration.Secrets;
using SAF.Configuration.Secrets.Contracts;

/// <summary>
/// Adds transparent secret resolution to a configuration builder.
/// </summary>
public static class SecretConfigurationBuilderExtensions
{
    /// <summary>
    /// Appends a source that resolves secret references (values starting with
    /// <see cref="SecretStoreOptions.ReferencePrefix"/>) in the configuration, overriding only the values
    /// that are references and leaving all other values untouched.
    /// </summary>
    /// <remarks>
    /// Call it last: a source added after it makes <c>Build()</c> throw an <see cref="InvalidOperationException"/>,
    /// because that source would answer first and a secret reference in it, also one a reload brings in, would
    /// reach the consumer as its literal token. The sources before it are built twice - once for the builder,
    /// once for the resolver - because a provider can only read the composed configuration by composing it
    /// itself. Hosts that build the root themselves avoid this; see the plugin system integration in
    /// SAF.Configuration.Secrets.Extensions.
    /// </remarks>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="configure">An optional callback to configure <see cref="SecretStoreOptions"/>.</param>
    /// <param name="configureProviders">
    /// An optional callback to register providers explicitly, in priority order. When omitted, all
    /// built-in providers for the current platform are registered.
    /// </param>
    /// <param name="policy">
    /// An optional policy that restricts which keys may refer to which secrets; without it, every reference is
    /// resolved. It is passed here, not registered in <paramref name="configureProviders"/>, so asking it does
    /// not run that callback.
    /// </param>
    /// <param name="loggerFactory">
    /// An optional logger factory for the resolver's warnings, such as a refused reference, and for the store;
    /// without it, nothing is logged.
    /// </param>
    /// <returns>The same <see cref="IConfigurationBuilder"/> instance for chaining.</returns>
    /// <exception cref="InvalidOperationException"><c>AddResolvedSecrets</c> was already called on the builder.</exception>
    public static IConfigurationBuilder AddResolvedSecrets(
        this IConfigurationBuilder builder,
        Action<SecretStoreOptions>? configure = null,
        Action<ISecretStoreBuilder>? configureProviders = null,
        ISecretReferencePolicy? policy = null,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ThrowIfBuiltEagerly(builder);
        ThrowIfAlreadyResolving(builder);

        builder.Add(new SecretResolvingConfigurationSource(
            configure, configureProviders, new StandaloneResolution(policy, loggerFactory), hostServices: null));
        return builder;
    }

    /// <summary>
    /// Internal overload that additionally passes the host <see cref="IServiceProvider"/> (available while
    /// plugin configuration is being built), so the resolver reads the reader and options directly from it
    /// instead of building a self-contained one.
    /// </summary>
    internal static IConfigurationBuilder AddResolvedSecrets(
        this IConfigurationBuilder builder,
        IServiceProvider? hostServices,
        Action<SecretStoreOptions>? configure = null,
        Action<ISecretStoreBuilder>? configureProviders = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ThrowIfBuiltEagerly(builder);
        ThrowIfAlreadyResolving(builder);

        builder.Add(new SecretResolvingConfigurationSource(configure, configureProviders, standalone: null, hostServices));
        return builder;
    }

    // Each resolving source reads the same references and the later one overrides every value of the earlier,
    // so the earlier one never takes effect - nor does its policy: a later call without one would resolve the
    // references the earlier one refused.
    private static void ThrowIfAlreadyResolving(IConfigurationBuilder builder)
    {
        if (!builder.Sources.Any(source => source is SecretResolvingConfigurationSource))
        {
            return;
        }

        throw new InvalidOperationException(
            $"{nameof(AddResolvedSecrets)} was already called on this builder. A second call would resolve the " +
            "same references again and override every value of the first, including the null of a reference " +
            "the first one's policy refused. Call it once.");
    }

    // A builder that is its own configuration root - ConfigurationManager, behind
    // Host.CreateApplicationBuilder().Configuration - builds every source as it is added. The resolving
    // source would then be built before the sources that follow it exist, so a reference from one of them
    // is neither resolved nor detectable as shadowing, and the consumer receives the literal token as its
    // credential. Refuse at registration rather than fail open at read time.
    private static void ThrowIfBuiltEagerly(IConfigurationBuilder builder)
    {
        if (builder is not IConfigurationRoot)
        {
            return;
        }

        throw new NotSupportedException(
            $"'{builder.GetType().Name}' builds every configuration source as soon as it is added, so " +
            $"{nameof(AddResolvedSecrets)} cannot see the sources added after it: a secret reference from " +
            "one of them would reach the consumer as its literal token instead of being resolved or " +
            $"reported. Compose the sources in a {nameof(ConfigurationBuilder)}, call " +
            $"{nameof(AddResolvedSecrets)} on that, and add the built root here - or use " +
            "SAF.Configuration.Secrets.Extensions, which resolves against the composed configuration root.");
    }
}

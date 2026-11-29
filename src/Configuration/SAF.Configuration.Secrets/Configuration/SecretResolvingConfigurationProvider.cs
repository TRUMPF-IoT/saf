// SPDX-FileCopyrightText: 2017-2026 TRUMPF Laser SE
//
// SPDX-License-Identifier: MPL-2.0

namespace SAF.Configuration.Secrets.Configuration;

using System.Globalization;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using SAF.Configuration.Secrets.Contracts;

/// <summary>
/// A configuration provider that replaces secret references (values starting with
/// <see cref="SecretStoreOptions.ReferencePrefix"/>) in the underlying configuration with the resolved
/// secret. Values that are not references are left untouched, and a reference the registered
/// <see cref="ISecretReferencePolicy"/> refuses reads as <see langword="null"/>. When
/// <see cref="SecretStoreOptions.AllowEnvironmentOverride"/> is enabled, an environment variable derived
/// from the store key takes precedence over the store (for provisioning in CI/containers).
/// </summary>
/// <remarks>
/// When a host <see cref="IServiceProvider"/> is available (the SAF plugin-system integration, via
/// <see cref="PluginConfigurationSourceContext.HostServices"/>), the reader and options are resolved from
/// it directly. The standalone <c>AddResolvedSecrets(IConfigurationBuilder, ...)</c> overload has no host
/// container, so it builds a small self-contained one from <c>configure</c>/<c>configureProviders</c> instead.
/// </remarks>
internal sealed class SecretResolvingConfigurationProvider : ConfigurationProvider, IDisposable
{
    private readonly IConfiguration _inner;
    private readonly IReadOnlyList<IConfigurationProvider> _shadowingProviders;
    private readonly bool _isChainedRoot;
    private readonly SecretStoreOptions _options;
    // PublicationOnly: the default mode caches a factory exception, latching a transient failure - a
    // custom provider's constructor, a shutdown race - for the process lifetime.
    private readonly Lazy<IServiceProvider> _services;
    private readonly Lazy<ISecretReader> _reader;
    private readonly Lazy<ISecretReferencePolicy> _policy;
    private readonly ILogger _logger;
    // Read only once a restrictive policy is known: without one the list is not used, so it is not checked either.
    private readonly Lazy<HashSet<string>> _environmentOverrideNames;
    private readonly IDisposable? _innerReloadRegistration;
    private ServiceProvider? _standaloneServices;
    private readonly Lock _refusalsLock = new();
    private HashSet<KeyValuePair<string, string>> _loggedRefusals = [];
    private Dictionary<string, string> _resolvedNames = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="inner">The configuration whose secret references are resolved.</param>
    /// <param name="shadowingProviders">
    /// The providers of <paramref name="inner"/> that come after this one in the configuration this
    /// provider is part of. A reference supplied by one of them cannot be overridden here, so it is
    /// reported instead of being passed through as its literal token.
    /// </param>
    /// <param name="isChainedRoot">
    /// <see langword="true"/> when <paramref name="inner"/> is chained into the same configuration as this
    /// provider and owned by that chain, <see langword="false"/> when it was built by (and belongs to) the
    /// source that created this provider. It also decides who reports a reload: a chained inner root is
    /// muted, so this provider raises the notification for every change, not only for changed secrets.
    /// </param>
    /// <param name="standalone">
    /// The policy and logger factory of the standalone overload; <see langword="null"/> with
    /// <paramref name="hostServices"/>, which supply both.
    /// </param>
    public SecretResolvingConfigurationProvider(
        IConfiguration inner,
        IReadOnlyList<IConfigurationProvider> shadowingProviders,
        bool isChainedRoot,
        Action<SecretStoreOptions>? configure,
        Action<ISecretStoreBuilder>? configureProviders,
        StandaloneResolution? standalone,
        IServiceProvider? hostServices)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(shadowingProviders);

        if (hostServices is not null)
        {
            _options = hostServices.GetRequiredService<IOptions<SecretStoreOptions>>().Value;
            _services = new Lazy<IServiceProvider>(hostServices);
            _logger = hostServices.GetRequiredService<ILogger<SecretResolvingConfigurationProvider>>();
            _policy = new Lazy<ISecretReferencePolicy>(
                () => GetSingleRegisteredPolicy(hostServices), LazyThreadSafetyMode.PublicationOnly);
        }
        else
        {
            // No host container (the standalone AddResolvedSecrets(IConfigurationBuilder, ...) overload):
            // options are needed even before a reader is built, so derive them directly from the callback.
            _options = new SecretStoreOptions();
            configure?.Invoke(_options);
            _services = new Lazy<IServiceProvider>(
                () => BuildStandaloneServices(configure, configureProviders, standalone?.LoggerFactory),
                LazyThreadSafetyMode.PublicationOnly);
            // Both passed in, not taken from the standalone container: using them must not run
            // configureProviders, which runs only once the store is read.
            _logger = standalone?.LoggerFactory?.CreateLogger<SecretResolvingConfigurationProvider>()
                ?? NullLogger<SecretResolvingConfigurationProvider>.Instance;
            _policy = new Lazy<ISecretReferencePolicy>(standalone?.Policy ?? new UnrestrictedSecretReferencePolicy());
        }

        _reader = new Lazy<ISecretReader>(
            () => _services.Value.GetRequiredService<ISecretStore>(), LazyThreadSafetyMode.PublicationOnly);
        if (_options.ResolveTimeout <= TimeSpan.Zero && _options.ResolveTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new InvalidOperationException(
                $"'{_options.ResolveTimeout}' cannot be used as {nameof(SecretStoreOptions.ResolveTimeout)}: it " +
                $"must be positive, or {nameof(Timeout)}.{nameof(Timeout.InfiniteTimeSpan)} to wait indefinitely.");
        }

        _environmentOverrideNames = new Lazy<HashSet<string>>(ReadEnvironmentOverrideNames, LazyThreadSafetyMode.PublicationOnly);

        _inner = inner;
        _shadowingProviders = shadowingProviders;
        _isChainedRoot = isChainedRoot;
        _innerReloadRegistration = ChangeToken.OnChange(() => _inner.GetReloadToken(), Reload);
    }

    // GetService returns the last registration, so a policy registered after AddSecretReferencePolicy (a plain
    // AddSingleton) would silently lift its restrictions; so would a Replace or RemoveAll, which leaves one or
    // no registration and is only seen against the policy AddSecretReferencePolicy remembered.
    private static ISecretReferencePolicy GetSingleRegisteredPolicy(IServiceProvider services)
    {
        var policies = services.GetServices<ISecretReferencePolicy>().ToList();
        if (policies.Count > 1)
        {
            throw new InvalidOperationException(
                $"{policies.Count} {nameof(ISecretReferencePolicy)} registrations were found, but transparent resolution "
                + $"uses exactly one. Combine them with {nameof(AnySecretReferencePolicy)} and register that once.");
        }

        var policy = policies.SingleOrDefault();
        var registered = services.GetService<RegisteredSecretReferencePolicy>();
        if (registered is not null && !ReferenceEquals(registered.Policy, policy))
        {
            throw new InvalidOperationException(
                $"The {nameof(ISecretReferencePolicy)} registered with AddSecretReferencePolicy was replaced or removed, "
                + $"which would lift its restrictions. Combine policies with {nameof(AnySecretReferencePolicy)} and "
                + "register that once instead.");
        }

        return policy ?? new UnrestrictedSecretReferencePolicy();
    }

    // Initial Load() intentionally lets a build-up exception (an unresolved reference, or the store
    // itself throwing) propagate: the host should fail fast rather than start with a missing credential.
    public override void Load() => Apply(Resolve(ScanReferences()));

    // Unlike Load(), a failure here must never reach the ChangeToken/file-watcher callback thread that
    // invokes it, or it takes the whole host down over what may be a transient store/reload failure.
    // Keep serving the last-known-good Data instead.
    private void Reload()
    {
        LoadResult result;
        try
        {
            var scan = ScanReferences();
            try
            {
                result = Resolve(scan);
            }
            catch (Exception ex)
            {
                // The policy has decided by now, so a refused reference still reads as null, and no new
                // reference is handed out as its literal token.
                _logger.LogWarning(
                    ex,
                    "Failed to resolve the secret references of a reload; a key that still refers to the same secret keeps its previous value, every other reference reads as null.");
                result = KeepPreviousValues(scan);
            }
        }
        catch (Exception ex)
        {
            // Nothing is known about the new references, so the previous values are all there is.
            _logger.LogWarning(ex, "Failed to reload secret-resolved configuration; keeping the previously resolved values.");

            // A chained inner root is muted, so its own changes reach consumers only through this
            // notification. Withholding it because the secrets could not be re-resolved would hide the
            // non-secret part of the reload as well.
            if (_isChainedRoot)
            {
                OnReload();
            }

            return;
        }

        var changed = !DataEquals(Data, result.Data);
        Apply(result);
        if (changed || _isChainedRoot)
        {
            OnReload();
        }
    }

    private void Apply(LoadResult result)
    {
        Data = result.Data;
        _resolvedNames = result.Names;
        LogRefusals(result.Refusals);
    }

    // Logged once the null is served: a reload that keeps the previous values serves none, so a warning
    // saying the key reads as null would be wrong. A refusal already logged by the previous load is not
    // logged again, or every unrelated reload would repeat it.
    private void LogRefusals(List<KeyValuePair<string, SecretReference>> refusals)
    {
        var current = refusals
            .Select(pair => new KeyValuePair<string, string>(pair.Key, pair.Value.ToString()))
            .ToHashSet();

        lock (_refusalsLock)
        {
            foreach (var (key, reference) in current.Where(refusal => !_loggedRefusals.Contains(refusal)))
            {
                _logger.LogWarning(
                    "The secret reference '{Reference}' at '{Key}' is not allowed there by the secret reference policy; it is not resolved, and this configuration serves null for the key.",
                    EscapeControlCharacters(reference),
                    EscapeControlCharacters(key));
            }

            _loggedRefusals = current;
        }
    }

    // Keys and references come from whoever writes the configuration; a line break in them would start a
    // line of its own in the log.
    private static string EscapeControlCharacters(string text)
    {
        if (!text.Any(char.IsControl))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (char.IsControl(character))
            {
                builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)character:X4}");
            }
            else
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private ReferenceScan ScanReferences()
    {
        var references = new Dictionary<string, SecretReference>(StringComparer.Ordinal);
        var referencedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var refusals = new List<KeyValuePair<string, SecretReference>>();

        foreach (var pair in _inner.AsEnumerable())
        {
            if (pair.Value is null || !SecretReference.TryParse(pair.Value, _options.ReferencePrefix, out var reference))
            {
                continue;
            }

            if (!_policy.Value.Allows(pair.Key, reference))
            {
                refusals.Add(new KeyValuePair<string, SecretReference>(pair.Key, reference));
                continue;
            }

            references.TryAdd(reference.Name, reference);
            referencedKeys[pair.Key] = reference.Name;
        }

        return new ReferenceScan(references, referencedKeys, refusals);
    }

    private LoadResult Resolve(ReferenceScan scan)
    {
        // Refused keys too: a later source answers before the null set here, so the consumer would read
        // the literal token as its value.
        ThrowIfShadowed(scan.ReferencedKeys.Keys.Concat(scan.Refusals.Select(pair => pair.Key)));

        var data = NullsForRefusals(scan);
        if (scan.ReferencedKeys.Count == 0)
        {
            return new LoadResult(data, scan.ReferencedKeys, scan.Refusals);
        }

        // Once per distinct reference, not once per configuration key: the same secret is routinely
        // referenced from several keys, and every resolution is a round-trip to the store.
        var resolved = ResolveAll(scan.References.Values, FindNamesNotReadFromEnvironment(scan.References.Values));
        foreach (var (key, name) in scan.ReferencedKeys)
        {
            data[key] = resolved[name];
        }

        return new LoadResult(data, scan.ReferencedKeys, scan.Refusals);
    }

    // Only a key that still refers to the secret it was resolved from keeps that value - compared as the store
    // compares names, so a change of case keeps it too; any other reference reads as null rather than as its
    // literal token. A key that no longer holds a reference serves its new value.
    private LoadResult KeepPreviousValues(ReferenceScan scan)
    {
        var data = NullsForRefusals(scan);
        foreach (var (key, name) in scan.ReferencedKeys)
        {
            data[key] = _resolvedNames.TryGetValue(key, out var previousName)
                && string.Equals(
                    SecretTargetName.Build(ns: null, previousName), SecretTargetName.Build(ns: null, name), StringComparison.Ordinal)
                && Data.TryGetValue(key, out var previousValue)
                    ? previousValue
                    : null;
        }

        return new LoadResult(data, scan.ReferencedKeys, scan.Refusals);
    }

    // Overridden with null, or the consumer would read the literal token.
    private static Dictionary<string, string?> NullsForRefusals(ReferenceScan scan)
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, _) in scan.Refusals)
        {
            data[key] = null;
        }

        return data;
    }

    // A reference that the configuration takes from a provider placed after this one cannot be replaced
    // here - that provider answers TryGet first, and the consumer would receive the literal secret://
    // token as its credential. Report it instead: silently handing out an unresolved reference is the
    // fail-open behaviour this provider exists to prevent.
    private void ThrowIfShadowed(IEnumerable<string> referencedKeys)
    {
        if (_shadowingProviders.Count == 0)
        {
            return;
        }

        var shadowed = referencedKeys
            .Where(key => _shadowingProviders.Any(provider => provider.TryGet(key, out _)))
            .ToList();

        if (shadowed.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"The secret reference(s) at {string.Join(", ", shadowed.Select(key => $"'{key}'"))} come from a " +
            "configuration source that was added after secret resolution, so the unresolved reference would " +
            "win over the resolved value. Add that source before the AddResolvedSecrets call.");
    }

    // The variable name folds characters, so different names can share one variable, and under a policy such as
    // KeyBoundSecretReferencePolicy whoever writes the configuration picks the names. No rule based on the names in
    // the configuration can tell which name a variable was set for, so only the names the host lists are read
    // from the environment then.
    private HashSet<string> FindNamesNotReadFromEnvironment(IReadOnlyCollection<SecretReference> references)
    {
        if (!_options.AllowEnvironmentOverride || _policy.Value is UnrestrictedSecretReferencePolicy)
        {
            return [];
        }

        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in references.Where(
            reference => !_environmentOverrideNames.Value.Contains(SecretTargetName.Build(ns: null, reference.Name))))
        {
            excluded.Add(reference.Name);
            var variable = BuildEnvironmentVariableName(reference.Name);
            if (Environment.GetEnvironmentVariable(variable) is not null)
            {
                _logger.LogWarning(
                    "The environment variable '{Variable}' is not used for the secret reference '{Reference}': with a secret reference policy, only the names listed in SecretStoreOptions.EnvironmentOverrideNames are read from the environment; it is read from the store.",
                    variable,
                    EscapeControlCharacters(reference.ToString()));
            }
        }

        return excluded;
    }

    // Names as the store compares them. Two that share a variable are refused, as the variable cannot tell which
    // of them it was set for; compared OrdinalIgnoreCase, as Windows looks variables up case-insensitively.
    private HashSet<string> ReadEnvironmentOverrideNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in _options.EnvironmentOverrideNames)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidOperationException(
                    $"{nameof(SecretStoreOptions.EnvironmentOverrideNames)} cannot contain an empty secret name.");
            }

            names.Add(SecretTargetName.Build(ns: null, name));
        }

        var shared = names
            .GroupBy(BuildEnvironmentVariableName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Skip(1).Any());
        if (shared is not null)
        {
            throw new InvalidOperationException(
                $"The names {string.Join(", ", shared.Select(name => $"'{EscapeControlCharacters(name)}'"))} in " +
                $"{nameof(SecretStoreOptions.EnvironmentOverrideNames)} share the environment variable '{shared.Key}', " +
                "so it cannot tell which of them it was set for. List only one of them.");
        }

        return names;
    }

    private Dictionary<string, string?> ResolveAll(
        Dictionary<string, SecretReference>.ValueCollection references, HashSet<string> namesNotReadFromEnvironment)
    {
        var timeout = new CancellationTokenSource();

        // A dedicated thread, not Task.Run: Load() is synchronous by contract and blocks its calling
        // thread until this completes, and a provider that blocks inside a synchronous call - the
        // in-box Windows one blocks in CredReadW, and any provider added through AddProvider<T> may do
        // the same - never yields, so the timeout below can only be enforced by a thread that isn't the
        // one running that call. That thread must also run off any SynchronizationContext the caller may
        // have, or a store whose continuations resume on it would deadlock instead of answering. But
        // asking the ThreadPool for that worker while also blocking one of the ThreadPool's own threads
        // waiting on it doubles the pool threads every concurrent resolve needs; under load (many hosts
        // starting concurrently, or this provider's own tests running in parallel) that starves the pool
        // and every resolve hangs until the pool's slow-start thread injection eventually catches up,
        // which can take minutes to hours. A thread of its own never competes with the pool for the
        // privilege of being waited on.
        var work = new TaskCompletionSource<Dictionary<string, string?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try
            {
                work.SetResult(ResolveAllAsync(references, namesNotReadFromEnvironment, timeout.Token).GetAwaiter().GetResult());
            }
            catch (Exception e)
            {
                work.SetException(e);
            }
        })
        {
            IsBackground = true,
            Name = $"{nameof(SecretResolvingConfigurationProvider)}.{nameof(ResolveAll)}"
        }.Start();

        var abandoned = false;
        try
        {
            // Task.Wait bounds the wait itself instead of relying on the token: a provider that blocks
            // inside a synchronous call never observes cancellation either, so waiting for the token to
            // come back is waiting forever.
            bool completed;
            try
            {
                completed = work.Task.Wait(ResolveWait);
            }
            catch (AggregateException)
            {
                // Wait(), unlike GetAwaiter().GetResult(), throws (wrapped) on a faulted antecedent
                // instead of just returning true. The fault completed within the timeout either way;
                // GetAwaiter().GetResult() below reports it as the single, unwrapped exception callers
                // of a synchronous Load() expect.
                completed = true;
            }

            if (!completed)
            {
                // Cancelling stays a courtesy to a cooperative provider; the wait is over either way.
                abandoned = true;
                timeout.Cancel();
                Abandon(work.Task, timeout);

                throw new TimeoutException(
                    $"Resolving {references.Count} secret reference(s) did not complete within {_options.ResolveTimeout}. " +
                    $"Raise {nameof(SecretStoreOptions)}.{nameof(SecretStoreOptions.ResolveTimeout)} or check that the " +
                    $"'{_options.ProviderName}' secret store provider is reachable.");
            }

            return work.Task.GetAwaiter().GetResult();
        }
        finally
        {
            if (!abandoned)
            {
                timeout.Dispose();
            }
        }
    }

    // Clamped because Task.Wait rejects anything above int.MaxValue milliseconds; a timeout of 24 days
    // is indistinguishable from waiting forever anyway.
    private TimeSpan ResolveWait => _options.ResolveTimeout == Timeout.InfiniteTimeSpan
        ? Timeout.InfiniteTimeSpan
        : TimeSpan.FromMilliseconds(Math.Min(_options.ResolveTimeout.TotalMilliseconds, int.MaxValue));

    // The abandoned resolve keeps running and still holds the token, so the source cannot be disposed
    // here; the continuation also observes its exception, which would otherwise go unobserved.
    private static void Abandon(Task task, CancellationTokenSource timeout)
        => _ = task.ContinueWith(
            completed =>
            {
                _ = completed.Exception;
                timeout.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private async Task<Dictionary<string, string?>> ResolveAllAsync(
        Dictionary<string, SecretReference>.ValueCollection references,
        HashSet<string> namesNotReadFromEnvironment,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var reference in references)
        {
            resolved[reference.Name] = await ResolveAsync(
                reference, !namesNotReadFromEnvironment.Contains(reference.Name), cancellationToken).ConfigureAwait(false);
        }

        return resolved;
    }

    private async Task<string?> ResolveAsync(SecretReference reference, bool mayOverride, CancellationToken cancellationToken)
    {
        if (_options.AllowEnvironmentOverride && mayOverride)
        {
            var variableName = BuildEnvironmentVariableName(reference.Name);
            var overrideValue = Environment.GetEnvironmentVariable(variableName);
            if (overrideValue is not null)
            {
                _logger.LogDebug(
                    "Secret reference '{Reference}' resolved from environment variable '{Variable}' instead of the store.",
                    EscapeControlCharacters(reference.ToString()),
                    variableName);
                return overrideValue;
            }
        }

        var value = await _reader.Value.GetSecretAsync(reference.Name, cancellationToken).ConfigureAwait(false);
        if (value is null && _options.ThrowOnUnresolvedReference)
        {
            throw new InvalidOperationException(
                $"The secret reference '{reference}' could not be resolved: no value named '{reference.Name}' " +
                $"was found by the '{_options.ProviderName}' secret store provider. Set " +
                $"{nameof(SecretStoreOptions.ThrowOnUnresolvedReference)} = false to pass unresolved " +
                "references through as null instead.");
        }

        return value;
    }

    private ServiceProvider BuildStandaloneServices(
        Action<SecretStoreOptions>? configure,
        Action<ISecretStoreBuilder>? configureProviders,
        ILoggerFactory? loggerFactory)
    {
        var services = new ServiceCollection();
        if (loggerFactory is not null)
        {
            // An instance: the container does not dispose it, the caller owns it.
            services.AddSingleton(loggerFactory);
        }

        services.AddLogging();
        var storeBuilder = services.AddSecretStore(configure);
        if (configureProviders is null)
        {
            storeBuilder.AddDefaults();
        }
        else
        {
            configureProviders(storeBuilder);
        }

        var built = services.BuildServiceProvider();

        // The standalone overload never asks the container for a policy; one registered there would be ignored.
        if (built.GetService<ISecretReferencePolicy>() is not null)
        {
            built.Dispose();
            throw new InvalidOperationException(
                $"An {nameof(ISecretReferencePolicy)} registered in configureProviders is not used by AddResolvedSecrets. "
                + "Pass it as the policy argument instead.");
        }

        // PublicationOnly lets several callers run this factory but keeps one value, and it disposes
        // none of them: without this, every loser's container would leak.
        var kept = Interlocked.CompareExchange(ref _standaloneServices, built, null) ?? built;
        if (!ReferenceEquals(kept, built))
        {
            built.Dispose();
        }

        return kept;
    }

    private string BuildEnvironmentVariableName(string name)
    {
        var prefix = _options.EnvironmentVariablePrefix;
        if (string.IsNullOrWhiteSpace(prefix) || !prefix.All(c => char.IsLetterOrDigit(c) || c == '_'))
        {
            throw new InvalidOperationException(
                $"'{prefix}' cannot be used as {nameof(SecretStoreOptions.EnvironmentVariablePrefix)}: it " +
                "must be non-empty and contain only letters, digits and underscores, otherwise the derived " +
                "variable name can never be set.");
        }

        // Derived from the namespaced store key, not the bare reference name, so two hosts sharing an
        // environment but using different namespaces do not share one override variable.
        var builder = new StringBuilder(prefix).Append("__");
        foreach (var character in SecretTargetName.Build(_options.Namespace, name))
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
            }
            else if (character == '/')
            {
                builder.Append("__");
            }
            else
            {
                builder.Append('_');
            }
        }

        return builder.ToString();
    }

    private static bool DataEquals(IDictionary<string, string?> left, Dictionary<string, string?> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var value) || value != pair.Value)
            {
                return false;
            }
        }

        return true;
    }

    private sealed record ReferenceScan(
        Dictionary<string, SecretReference> References,
        Dictionary<string, string> ReferencedKeys,
        List<KeyValuePair<string, SecretReference>> Refusals);

    private sealed record LoadResult(
        Dictionary<string, string?> Data,
        Dictionary<string, string> Names,
        List<KeyValuePair<string, SecretReference>> Refusals);

    public void Dispose()
    {
        _innerReloadRegistration?.Dispose();

        // A chained inner root is owned by the chain it was added to, not by this provider.
        if (!_isChainedRoot)
        {
            (_inner as IDisposable)?.Dispose();
        }

        _standaloneServices?.Dispose();
    }
}

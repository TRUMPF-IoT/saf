// SPDX-FileCopyrightText: 2017-2026 TRUMPF Laser SE
//
// SPDX-License-Identifier: MPL-2.0

namespace SAF.Configuration.Secrets.Tests;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using SAF.Configuration.Secrets.Configuration;
using SAF.Configuration.Secrets.Contracts;
using Xunit;

public sealed class SecretReferencePolicyTests : IDisposable
{
    private const string Reference = "secret://db/pw";

    private readonly StoreUse _store = new();
    private readonly CapturingLogger _logger = new();
    private readonly List<ServiceProvider> _hostServices = [];

    public void Dispose()
    {
        foreach (var hostServices in _hostServices)
        {
            hostServices.Dispose();
        }
    }

    [Fact]
    public void ResolvesAReferenceThePolicyAllows()
    {
        using var config = ResolveWithPolicy(new() { ["Db:Password"] = Reference });

        Assert.Equal("value:app/db/pw", config["Db:Password"]);
        Assert.Empty(_logger.Warnings);
    }

    [Fact]
    public void RefusedReference_ReadsAsNull_WithoutReadingTheStore()
    {
        // Another name than the allowed one: the store is asked once per name, so a shared name would hide a
        // refused reference being fetched.
        using var config = ResolveWithPolicy(new() { ["Db:Password"] = Reference, ["Db:Host"] = "secret://db/other" });

        Assert.Null(config["Db:Host"]);
        Assert.Contains(new KeyValuePair<string, string?>("Db:Host", null), config.AsEnumerable());
        Assert.Equal("value:app/db/pw", config["Db:Password"]);
        Assert.Equal(["app/db/pw"], _store.Requests);
    }

    [Fact]
    public void RefusedReference_IsLogged_WithItsKeyAndReference()
    {
        using var config = ResolveWithPolicy(new() { ["Db:Host"] = Reference });

        var warning = Assert.Single(_logger.Warnings);
        Assert.Contains("'Db:Host'", warning, StringComparison.Ordinal);
        Assert.Contains($"'{Reference}'", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusedReference_IsLogged_WithControlCharactersEscaped()
    {
        using var config = ResolveWithPolicy(new() { ["Db:Host\nwarn: forged"] = "secret://y\r\nwarn: forged" });

        var warning = Assert.Single(_logger.Warnings);
        Assert.DoesNotContain('\n', warning);
        Assert.DoesNotContain('\r', warning);
        Assert.Contains("'Db:Host\\u000Awarn: forged'", warning, StringComparison.Ordinal);
        Assert.Contains("'secret://y\\u000D\\u000Awarn: forged'", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusedReference_IsLoggedOnce_UntilItChanges()
    {
        var inner = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Host"] = Reference, ["Db:User"] = Reference, ["Db:Port"] = "1" })
            .Build();
        using var config = (ConfigurationRoot)inner.ResolveSecrets(HostServices(Policy()));
        Assert.Equal(2, _logger.Warnings.Count);

        inner["Db:Port"] = "2";
        inner.Reload();
        Assert.Equal(2, _logger.Warnings.Count);

        inner["Db:User"] = "secret://db/user";
        inner.Reload();
        Assert.Equal(3, _logger.Warnings.Count);

        inner["Db:User"] = "admin";
        inner.Reload();
        inner["Db:User"] = "secret://db/user";
        inner.Reload();
        Assert.Equal(4, _logger.Warnings.Count);
    }

    [Fact]
    public void OnlyRefusedReferences_LeaveTheStoreUnbuilt()
    {
        using var config = ResolveWithPolicy(new() { ["Db:Host"] = Reference });

        Assert.Null(config["Db:Host"]);
        Assert.Equal(0, _store.ProvidersBuilt);
    }

    [Fact]
    public void APolicyRegisteredBesideAddSecretReferencePolicy_FailsTheLoad()
    {
        var hostServices = HostServices(Policy(), configure: services => services.AddSingleton<ISecretReferencePolicy>(new RecordingPolicy()));

        var ex = Assert.Throws<InvalidOperationException>(() => Resolve(new() { ["Db:Host"] = Reference }, hostServices));

        Assert.Contains(nameof(AnySecretReferencePolicy), ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, _store.ProvidersBuilt);
    }

    [Fact]
    public void APolicyReplacedAfterAddSecretReferencePolicy_FailsTheLoad()
    {
        var hostServices = HostServices(
            Policy(), configure: services => services.Replace(ServiceDescriptor.Singleton<ISecretReferencePolicy>(new RecordingPolicy())));

        var ex = Assert.Throws<InvalidOperationException>(() => Resolve(new() { ["Db:Host"] = Reference }, hostServices));

        Assert.Contains("replaced or removed", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, _store.ProvidersBuilt);
    }

    [Fact]
    public void APolicyRemovedAfterAddSecretReferencePolicy_FailsTheLoad()
    {
        var hostServices = HostServices(Policy(), configure: services => services.RemoveAll<ISecretReferencePolicy>());

        var ex = Assert.Throws<InvalidOperationException>(() => Resolve(new() { ["Db:Host"] = Reference }, hostServices));

        Assert.Contains("replaced or removed", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AConfigurationThatChainsAResolvedRoot_IsRefused(int depth)
    {
        IConfigurationRoot inner = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Host"] = Reference })
            .AddResolvedSecrets(o => o.Namespace = "app", RecordingProviders)
            .Build();
        for (var level = 0; level < depth; level++)
        {
            inner = new ConfigurationBuilder().AddConfiguration(inner).Build();
        }

        var ex = Assert.Throws<InvalidOperationException>(() => inner.ResolveSecrets(HostServices(Policy())));

        Assert.Contains("already resolves secret references", ex.Message, StringComparison.Ordinal);
    }

    // A ConfigurationManager that chains itself overflows in its own reload tokens, so a bare root stands in.
    [Fact]
    public void ResolvesSecrets_StopsAtARootThatChainsItself()
        => Assert.False(SecretConfigurationRootExtensions.ResolvesSecrets(
            new SelfChainingRoot(), new HashSet<IConfiguration>(ReferenceEqualityComparer.Instance)));

    [Fact]
    public void WithoutAPolicy_ResolvesAReferenceInEveryKey()
    {
        using var config = Resolve(new() { ["Db:Host"] = Reference }, HostServices(policy: null));

        Assert.Equal("value:app/db/pw", config["Db:Host"]);
    }

    [Fact]
    public void AsksThePolicy_WithTheKeyAndTheReference()
    {
        var policy = new RecordingPolicy();
        using var config = Resolve(new() { ["Db:Password"] = Reference, ["Db:Host"] = "localhost" }, HostServices(policy));

        Assert.Equal([("Db:Password", Reference)], policy.Questions);
    }

    [Fact]
    public void RefusesAReferenceThatOnlyAppearsOnReload_AndLogsIt()
    {
        var inner = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Host"] = "localhost" }).Build();
        using var config = (ConfigurationRoot)inner.ResolveSecrets(HostServices(Policy()));

        inner["Db:Host"] = Reference;
        inner.Reload();

        Assert.Null(config["Db:Host"]);
        Assert.Single(_logger.Warnings);
        Assert.Equal(0, _store.ProvidersBuilt);
    }

    [Fact]
    public void StandaloneResolution_HonoursThePolicyItIsGiven()
    {
        using var config = (ConfigurationRoot)new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Password"] = Reference, ["Db:Host"] = Reference })
            .AddResolvedSecrets(o => o.Namespace = "app", RecordingProviders, Policy())
            .Build();

        Assert.Equal("value:app/db/pw", config["Db:Password"]);
        Assert.Null(config["Db:Host"]);
    }

    [Fact]
    public void StandaloneResolution_LogsARefusedReference_ToTheLoggerFactoryItIsGiven()
    {
        var providersConfigured = false;
        using var config = (ConfigurationRoot)new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Host"] = Reference })
            .AddResolvedSecrets(o => o.Namespace = "app", _ => providersConfigured = true, Policy(), new CapturingLoggerFactory(_logger))
            .Build();

        var warning = Assert.Single(_logger.Warnings);
        Assert.Contains("'Db:Host'", warning, StringComparison.Ordinal);
        Assert.False(providersConfigured);
    }

    [Fact]
    public void ARefusal_IsNotLogged_WhenTheLoadFails()
    {
        Assert.Throws<InvalidOperationException>(() => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Host"] = Reference })
            .AddResolvedSecrets(o => o.Namespace = "app", RecordingProviders, Policy(), new CapturingLoggerFactory(_logger))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Password"] = Reference })
            .Build());

        Assert.Empty(_logger.Warnings);
    }

    // db/missing is allowed but not in the store, so resolving the reload fails.
    [Fact]
    public void FailedReload_ServesNullForARefusedReference_AndLogsIt()
    {
        var (inner, config) = ResolveForReload(new() { ["Db:Host"] = "localhost" });
        using (config)
        {
            inner["Db:Host"] = Reference;
            inner["Db:User"] = "secret://db/missing";
            inner.Reload();

            Assert.Null(config["Db:Host"]);
            Assert.Equal(2, _logger.Warnings.Count);
            Assert.StartsWith("Failed to resolve", _logger.Warnings[0], StringComparison.Ordinal);
            Assert.Contains("'Db:Host'", _logger.Warnings[1], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FailedReload_KeepsTheValueOfAKeyThatStillRefersToTheSameSecret()
    {
        var (inner, config) = ResolveForReload(new() { ["Db:Password"] = Reference });
        using (config)
        {
            inner["Db:User"] = "secret://db/missing";
            inner.Reload();

            Assert.Equal("value:app/db/pw", config["Db:Password"]);
        }
    }

    [Fact]
    public void FailedReload_KeepsTheValueOfAKeyWhoseReferenceOnlyChangedCase()
    {
        var (inner, config) = ResolveForReload(new() { ["Db:Password"] = Reference });
        using (config)
        {
            inner["Db:Password"] = "secret://DB/PW";
            inner["Db:User"] = "secret://db/missing";
            inner.Reload();

            Assert.Equal("value:app/db/pw", config["Db:Password"]);
        }
    }

    [Fact]
    public void FailedReload_ServesNull_ForANewOrChangedReference()
    {
        var (inner, config) = ResolveForReload(new() { ["Db:Password"] = Reference });
        using (config)
        {
            inner["Db:Password"] = "secret://db/other";
            inner["Db:User"] = "secret://db/missing";
            inner.Reload();

            Assert.Null(config["Db:Password"]);
            Assert.Null(config["Db:User"]);
        }
    }

    [Fact]
    public void FailedReload_ServesTheNewValue_OfAKeyThatNoLongerRefersToASecret()
    {
        var (inner, config) = ResolveForReload(new() { ["Db:Password"] = Reference });
        using (config)
        {
            inner["Db:Password"] = "plain";
            inner["Db:User"] = "secret://db/missing";
            inner.Reload();

            Assert.Equal("plain", config["Db:Password"]);
        }
    }

    private (IConfigurationRoot Inner, ConfigurationRoot Config) ResolveForReload(Dictionary<string, string?> values)
    {
        var inner = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var policy = new SecretReferenceAllowList([new("Db:Password", "db/pw"), new("Db:Password", "db/other"), new("Db:User", "db/missing")]);
        return (inner, (ConfigurationRoot)inner.ResolveSecrets(HostServices(policy)));
    }

    [Fact]
    public void StandaloneResolution_PassesTheLoggerFactoryToTheStore()
    {
        var factory = new CapturingLoggerFactory(_logger);
        var probe = new LoggerFactoryProbe();
        using var config = (ConfigurationRoot)new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Password"] = Reference })
            .AddResolvedSecrets(
                o => o.Namespace = "app",
                providers =>
                {
                    RecordingProviders(providers);
                    providers.Services.AddSingleton(probe);
                    providers.AddProvider<ProbingProvider>();
                },
                loggerFactory: factory)
            .Build();

        Assert.Same(factory, probe.Factory);
    }

    // Both would read the same references, and the later one without a policy would resolve what the
    // earlier one refused.
    [Fact]
    public void StandaloneResolution_RefusesASecondCall_ThatWouldLiftThePolicy()
    {
        var builder = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Host"] = Reference })
            .AddResolvedSecrets(o => o.Namespace = "app", RecordingProviders, Policy());

        Assert.Throws<InvalidOperationException>(() => builder.AddResolvedSecrets(o => o.Namespace = "app", RecordingProviders));

        using var config = (ConfigurationRoot)builder.Build();
        Assert.Null(config["Db:Host"]);
    }

    [Fact]
    public void StandaloneResolution_DoesNotRunConfigureProviders_ForRefusedReferences()
    {
        var providersConfigured = false;
        using var config = (ConfigurationRoot)new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Host"] = Reference })
            .AddResolvedSecrets(o => o.Namespace = "app", _ => providersConfigured = true, Policy())
            .Build();

        Assert.Null(config["Db:Host"]);
        Assert.False(providersConfigured);
    }

    [Fact]
    public void StandaloneResolution_DoesNotRunConfigureProviders_ForAReferenceFromTheEnvironment()
    {
        const string variable = "SECRET__standalone__db__pw";
        Environment.SetEnvironmentVariable(variable, "from-environment");
        try
        {
            var providersConfigured = false;
            using var config = (ConfigurationRoot)new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Password"] = Reference })
                .AddResolvedSecrets(
                    o =>
                    {
                        o.Namespace = "standalone";
                        o.AllowEnvironmentOverride = true;
                        o.EnvironmentOverrideNames.Add("db/pw");
                    },
                    _ => providersConfigured = true,
                    Policy())
                .Build();

            Assert.Equal("from-environment", config["Db:Password"]);
            Assert.False(providersConfigured);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void StandaloneResolution_RefusesAPolicyRegisteredWithTheProviders()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Password"] = Reference })
            .AddResolvedSecrets(o => o.Namespace = "app", providers =>
            {
                RecordingProviders(providers);
                providers.Services.AddSecretReferencePolicy(Policy());
            })
            .Build());

        Assert.Contains("policy argument", ex.Message, StringComparison.Ordinal);
    }

    // The later source answers before the null the resolver sets, so the consumer would read the literal
    // token as its value.
    [Fact]
    public void StandaloneResolution_ReportsARefusedReferenceFromALaterSource()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new ConfigurationBuilder()
            .AddResolvedSecrets(o => o.Namespace = "app", RecordingProviders, Policy())
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Db:Host"] = Reference })
            .Build());

        Assert.Contains("'Db:Host'", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, _store.ProvidersBuilt);
    }

    // Without a policy any key may refer to any secret, so a shared variable gives no one more than they have.
    [Fact]
    public void WithoutAPolicy_NamesSharingAVariable_AreAllReadFromIt()
    {
        const string variable = "SECRET__app__shared__conn_1__pw";
        Environment.SetEnvironmentVariable(variable, "from-environment");
        try
        {
            using var config = Resolve(
                new() { ["Shared:Conn-1:Pw"] = "secret://shared/conn-1/pw", ["Shared:Conn_1:Pw"] = "secret://shared/conn_1/pw" },
                HostServices(policy: null, allowEnvironmentOverride: true));

            Assert.Equal("from-environment", config["Shared:Conn-1:Pw"]);
            Assert.Equal("from-environment", config["Shared:Conn_1:Pw"]);
            Assert.Empty(_logger.Warnings);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void WithoutAPolicy_ANameIsReadFromTheEnvironment_WhateverItsCase()
    {
        const string variable = "SECRET__app__own__conn_1__pw";
        Environment.SetEnvironmentVariable(variable, "from-environment");
        try
        {
            using var config = Resolve(
                new() { ["Own:Conn-1:Pw"] = "secret://own/conn-1/pw", ["Own:CONN-1:Pw2"] = "secret://OWN/CONN-1/PW" },
                HostServices(policy: null, allowEnvironmentOverride: true));

            Assert.Equal("from-environment", config["Own:Conn-1:Pw"]);
            Assert.Equal("from-environment", config["Own:CONN-1:Pw2"]);
            Assert.Empty(_logger.Warnings);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("listed/conn-1/pw", "Listed:Conn-1:Pw", "secret://listed/conn-1/pw", "SECRET__app__listed__conn_1__pw")]
    [InlineData("LISTED/Conn-2/PW", "Listed:Conn-2:Pw", "secret://listed/conn-2/pw", "SECRET__app__listed__conn_2__pw")]
    public void WithAPolicy_AListedName_IsReadFromTheEnvironment(string listed, string key, string reference, string variable)
    {
        Environment.SetEnvironmentVariable(variable, "from-environment");
        try
        {
            using var config = Resolve(
                new() { [key] = reference },
                HostServices(new KeyBoundSecretReferencePolicy(), allowEnvironmentOverride: true, environmentOverrideNames: [listed]));

            Assert.Equal("from-environment", config[key]);
            Assert.Empty(_logger.Warnings);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    // The variable was set for gap/a--b/pw; gap/a/b/pw, which a writer can refer to from Gap:A:B:Pw, maps to it too.
    [Fact]
    public void WithAPolicy_AnUnlistedNameSharingAListedNamesVariable_IsReadFromTheStore_AndLogged()
    {
        const string variable = "SECRET__app__gap__a__b__pw";
        Environment.SetEnvironmentVariable(variable, "set-for-a--b");
        try
        {
            using var config = Resolve(
                new() { ["Gap:A:B:Pw"] = "secret://gap/a/b/pw" },
                HostServices(new KeyBoundSecretReferencePolicy(), allowEnvironmentOverride: true, environmentOverrideNames: ["gap/a--b/pw"]));

            Assert.Equal("value:app/gap/a/b/pw", config["Gap:A:B:Pw"]);
            var warning = Assert.Single(_logger.Warnings);
            Assert.Contains($"'{variable}'", warning, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void WithAPolicy_AnUnlistedName_IsReadFromTheStore_WithoutAWarning_WhenItsVariableIsUnset()
    {
        using var config = Resolve(
            new() { ["Unset:Conn-1:Pw"] = "secret://unset/conn-1/pw" },
            HostServices(new KeyBoundSecretReferencePolicy(), allowEnvironmentOverride: true));

        Assert.Equal("value:app/unset/conn-1/pw", config["Unset:Conn-1:Pw"]);
        Assert.Empty(_logger.Warnings);
    }

    // A colliding name the writer adds does not take the listed name off the environment.
    [Fact]
    public void WithAPolicy_ANameSharingTheVariable_DoesNotSwitchOffAListedName()
    {
        const string variable = "SECRET__app__plain__conn1__pw";
        Environment.SetEnvironmentVariable(variable, "from-environment");
        try
        {
            using var config = Resolve(
                new() { ["Plain:Conn1:Pw"] = "secret://plain/conn1/pw", ["Plain:Conn1--Pw"] = "secret://plain/conn1--pw" },
                HostServices(new KeyBoundSecretReferencePolicy(), allowEnvironmentOverride: true, environmentOverrideNames: ["plain/conn1/pw"]));

            Assert.Equal("from-environment", config["Plain:Conn1:Pw"]);
            Assert.Equal("value:app/plain/conn1--pw", config["Plain:Conn1--Pw"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("opcua/conn-1/pw", "opcua/conn_1/pw")]
    [InlineData("a/b", "a--b")]
    public void ListedNamesSharingAVariable_FailTheLoad(string first, string second)
    {
        var hostServices = HostServices(new KeyBoundSecretReferencePolicy(), allowEnvironmentOverride: true, environmentOverrideNames: [first, second]);

        var ex = Assert.Throws<InvalidOperationException>(() => Resolve(new() { ["Db:Password"] = "secret://db/password" }, hostServices));

        Assert.Contains(nameof(SecretStoreOptions.EnvironmentOverrideNames), ex.Message, StringComparison.Ordinal);
        Assert.Contains($"'{second}'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListedNamesDifferingOnlyInCase_AreOneName()
    {
        using var config = Resolve(
            new() { ["Db:Password"] = "secret://db/password" },
            HostServices(new KeyBoundSecretReferencePolicy(), allowEnvironmentOverride: true, environmentOverrideNames: ["db/pw", "DB/PW"]));

        Assert.Equal("value:app/db/password", config["Db:Password"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void AnEmptyListedName_FailsTheLoad(string name)
    {
        var hostServices = HostServices(new KeyBoundSecretReferencePolicy(), allowEnvironmentOverride: true, environmentOverrideNames: [name]);

        var ex = Assert.Throws<InvalidOperationException>(() => Resolve(new() { ["Db:Password"] = "secret://db/password" }, hostServices));

        Assert.Contains(nameof(SecretStoreOptions.EnvironmentOverrideNames), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListedNames_AreNotChecked_WhenOverridesAreOff()
    {
        using var config = Resolve(
            new() { ["Db:Password"] = "secret://db/password" },
            HostServices(new KeyBoundSecretReferencePolicy(), environmentOverrideNames: ["a/b", "a--b", ""]));

        Assert.Equal("value:app/db/password", config["Db:Password"]);
    }

    // The docs say the list is not used without a policy.
    [Fact]
    public void ListedNames_AreNotChecked_WithoutAPolicy()
    {
        using var config = Resolve(
            new() { ["Db:Password"] = "secret://db/password" },
            HostServices(policy: null, allowEnvironmentOverride: true, environmentOverrideNames: ["a/b", "a--b", ""]));

        Assert.Equal("value:app/db/password", config["Db:Password"]);
    }

    private void RecordingProviders(ISecretStoreBuilder providers)
    {
        providers.Services.AddSingleton(_store);
        providers.AddProvider<RecordingProvider>();
    }

    private static SecretReferenceAllowList Policy() => new([new("Db:Password", "db/pw")]);

    private ConfigurationRoot ResolveWithPolicy(Dictionary<string, string?> values)
        => Resolve(values, HostServices(Policy()));

    private static ConfigurationRoot Resolve(Dictionary<string, string?> values, IServiceProvider hostServices)
        => (ConfigurationRoot)new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .AddResolvedSecrets(hostServices)
            .Build();

    private ServiceProvider HostServices(
        ISecretReferencePolicy? policy,
        bool allowEnvironmentOverride = false,
        Action<IServiceCollection>? configure = null,
        IReadOnlyList<string>? environmentOverrideNames = null)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ILogger<SecretResolvingConfigurationProvider>>(_logger)
            .AddSingleton(_store);
        services.AddSecretStore(o =>
        {
            o.Namespace = "app";
            o.AllowEnvironmentOverride = allowEnvironmentOverride;
            foreach (var name in environmentOverrideNames ?? [])
            {
                o.EnvironmentOverrideNames.Add(name);
            }
        }).AddProvider<RecordingProvider>();
        if (policy is not null)
        {
            services.AddSecretReferencePolicy(policy);
        }

        configure?.Invoke(services);

        var hostServices = services.BuildServiceProvider();
        _hostServices.Add(hostServices);
        return hostServices;
    }

    private sealed class StoreUse
    {
        public int ProvidersBuilt { get; set; }

        public List<string> Requests { get; } = [];
    }

    private sealed class RecordingProvider : ISecretStoreProvider
    {
        private readonly StoreUse _use;

        public RecordingProvider(StoreUse use)
        {
            _use = use;
            _use.ProvidersBuilt++;
        }

        public string Name => "recording";

        public bool IsAvailable => true;

        public Task<string?> GetSecretAsync(string name, CancellationToken cancellationToken = default)
        {
            _use.Requests.Add(name);
            return Task.FromResult<string?>(name.EndsWith("/missing", StringComparison.Ordinal) ? null : $"value:{name}");
        }

        public Task SetSecretAsync(string name, string value, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RemoveSecretAsync(string name, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class RecordingPolicy : ISecretReferencePolicy
    {
        public List<(string Key, string Reference)> Questions { get; } = [];

        public bool Allows(string key, SecretReference reference)
        {
            Questions.Add((key, reference.ToString()));
            return true;
        }
    }

    private sealed class SelfChainingRoot : IConfigurationRoot
    {
        public SelfChainingRoot() => Providers = [new ChainedConfigurationProvider(new ChainedConfigurationSource { Configuration = this })];

        public IEnumerable<IConfigurationProvider> Providers { get; }

        public string? this[string key]
        {
            get => null;
            set => throw new NotSupportedException();
        }

        public IEnumerable<IConfigurationSection> GetChildren() => [];

        public IChangeToken GetReloadToken() => new CancellationChangeToken(CancellationToken.None);

        public IConfigurationSection GetSection(string key) => throw new NotSupportedException();

        public void Reload()
        {
        }
    }

    private sealed class CapturingLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class LoggerFactoryProbe
    {
        public ILoggerFactory? Factory { get; set; }
    }

    private sealed class ProbingProvider : ISecretStoreProvider
    {
        public ProbingProvider(LoggerFactoryProbe probe, ILoggerFactory factory) => probe.Factory = factory;

        public string Name => "probing";

        public bool IsAvailable => false;

        public Task<string?> GetSecretAsync(string name, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task SetSecretAsync(string name, string value, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RemoveSecretAsync(string name, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class CapturingLogger : ILogger<SecretResolvingConfigurationProvider>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}

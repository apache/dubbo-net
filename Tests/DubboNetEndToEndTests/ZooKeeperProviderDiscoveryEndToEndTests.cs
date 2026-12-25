/*
 * Licensed to the Apache Software Foundation (ASF) under one or more
 * contributor license agreements. See the NOTICE file distributed with
 * this work for additional information regarding copyright ownership.
 * The ASF licenses this file to You under the Apache License, Version 2.0
 * (the "License"); you may not use this file except in compliance with
 * the License. You may obtain a copy of the License at
 *
 *   http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using DubboNet.Clients;
using DubboNet.Clients.RegistryClient;
using DubboNet.Registry;
using DubboNet.Testing;
using org.apache.zookeeper;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Xunit;

namespace DubboNetEndToEndTests;

[Collection(EndToEndTestCollection.Name)]
public sealed class ZooKeeperProviderDiscoveryEndToEndTests
{
    [EndToEndTheory]
    [InlineData("3.3.6", 20880)]
    public async Task Production_reader_discovers_published_provider_from_real_zookeeper(
        string version, int providerPort)
    {
        await using var zookeeper = new MyZookeeper(
            EndToEndTestCatalog.GetRegistryAddress(EndToEndTestCatalog.ZooKeeper));
        using var discovery = new ProviderDiscovery(zookeeper, null!, EndToEndRegistryLayout.RootPath(version) + "/",
            new PassiveWatcher(), _ => Task.CompletedTask, () => { });

        var result = await discovery.GetProviderEndPointsAsync(EndToEndTestCatalog.EchoService);

        Assert.Equal(ProviderRegistrySnapshotState.Available, result.State);
        Assert.Contains(result.EndPoints, endpoint =>
            endpoint.Scheme == "dubbo"
            && endpoint.EndPoint.Port == providerPort
            && endpoint.Interface == EndToEndTestCatalog.EchoService
            && endpoint.Version == "1.0.0"
            && endpoint.Group == $"dubbonet-{version}");
    }

    [EndToEndTheory]
    [InlineData(20880, 20881)]
    public async Task Real_watches_follow_missing_service_creation_empty_providers_and_recreation(
        int initialPort, int replacementPort)
    {
        const string service = "com.example.RegistryRecovery";
        string root = "/dubbonet-discovery-" + Guid.NewGuid().ToString("N");
        string servicePath = root + "/" + service;
        string providersPath = servicePath + "/providers";
        await using var zookeeper = new MyZookeeper(
            EndToEndTestCatalog.GetRegistryAddress(EndToEndTestCatalog.ZooKeeper));
        // Providers mutate the registry through a separate session from the consumer.
        await using var publisher = new MyZookeeper(
            EndToEndTestCatalog.GetRegistryAddress(EndToEndTestCatalog.ZooKeeper));
        Assert.True(await publisher.ConnectZooKeeperAsync());
        ZooKeeper writer = publisher.zooKeeper;
        var createdPaths = new List<string>();
        int generation = 0;
        var changes = Channel.CreateUnbounded<(int Generation, ProviderRegistrySnapshot Snapshot)>();

        async Task CreateAsync(string path)
        {
            await writer.createAsync(path, Array.Empty<byte>(), ZooDefs.Ids.OPEN_ACL_UNSAFE,
                CreateMode.PERSISTENT);
            createdPaths.Add(path);
        }

        string ProviderPath(int port) => providersPath + "/" + Uri.EscapeDataString(
            $"dubbo://127.0.0.1:{port}/{service}?application=registry-recovery");

        try
        {
            await CreateAsync(root);
            ProviderDiscovery? discovery = null;
            discovery = new ProviderDiscovery(zookeeper, null!, root + "/", new PassiveWatcher(),
                async name =>
                {
                    try
                    {
                        int startedInGeneration = Volatile.Read(ref generation);
                        var snapshot = await discovery!.GetProviderEndPointsAsync(name);
                        changes.Writer.TryWrite((startedInGeneration, snapshot));
                    }
                    catch (Exception error)
                    {
                        changes.Writer.TryComplete(error);
                        throw;
                    }
                }, () => { });
            using (discovery)
            {
                Assert.Equal(ProviderRegistrySnapshotState.Empty,
                    (await discovery.GetProviderEndPointsAsync(service)).State);
                await CreateAsync(servicePath);
                await CreateAsync(providersPath);
                await CreateAsync(ProviderPath(initialPort));
                ProviderRegistrySnapshot initial = await NextSnapshotAsync(changes.Reader,
                    ProviderRegistrySnapshotState.Available);
                Assert.Equal(initialPort, Assert.Single(initial.EndPoints).EndPoint.Port);

                int emptyGeneration = Interlocked.Increment(ref generation);
                await writer.deleteAsync(ProviderPath(initialPort));
                ProviderRegistrySnapshot empty = await NextSnapshotAsync(changes.Reader,
                    ProviderRegistrySnapshotState.Empty, minimumGeneration: emptyGeneration);
                Assert.Empty(empty.EndPoints);

                int deletionGeneration = Interlocked.Increment(ref generation);
                await writer.deleteAsync(providersPath);
                // A queued Empty from deleting the last provider is not evidence
                // that deletion of the providers directory was observed.
                await NextSnapshotAsync(changes.Reader, ProviderRegistrySnapshotState.Empty,
                    snapshot => snapshot.ErrorInfo == $"no provider in [{service}]",
                    minimumGeneration: deletionGeneration);
                await writer.deleteAsync(servicePath);
                await CreateAsync(servicePath);
                await CreateAsync(providersPath);
                await CreateAsync(ProviderPath(replacementPort));
                ProviderRegistrySnapshot restored = await NextSnapshotAsync(changes.Reader,
                    ProviderRegistrySnapshotState.Available);
                Assert.Equal(replacementPort, Assert.Single(restored.EndPoints).EndPoint.Port);
            }
        }
        finally
        {
            // This test owns only its unique subtree; never modify provider fixtures.
            foreach (string path in createdPaths.AsEnumerable().Reverse().Distinct())
            {
                try { await writer.deleteAsync(path); }
                catch (KeeperException.NoNodeException) { }
            }
        }
    }

    [EndToEndTheory]
    [InlineData(20880, 20881)]
    public async Task Expired_session_restores_watches_for_available_and_empty_services(
        int initialPort, int replacementPort)
    {
        string address = EndToEndTestCatalog.GetRegistryAddress(EndToEndTestCatalog.ZooKeeper);
        string root = "/dubbonet-session-recovery-" + Guid.NewGuid().ToString("N");
        string[] services = { "com.example.AvailableService", "com.example.EmptyService" };
        await using var publisher = new MyZookeeper(address);
        Assert.True(await publisher.ConnectZooKeeperAsync());
        ZooKeeper writer = publisher.zooKeeper;
        var createdPaths = new List<string>();

        async Task CreateAsync(string path)
        {
            await writer.createAsync(path, Array.Empty<byte>(), ZooDefs.Ids.OPEN_ACL_UNSAFE,
                CreateMode.PERSISTENT);
            createdPaths.Add(path);
        }

        string ProviderPath(string service, int port) => root + "/" + service + "/providers/"
            + Uri.EscapeDataString($"dubbo://127.0.0.1:{port}/{service}?application=session-recovery");

        try
        {
            await CreateAsync(root);
            foreach (string service in services)
            {
                await CreateAsync(root + "/" + service);
                await CreateAsync(root + "/" + service + "/providers");
                await CreateAsync(ProviderPath(service, initialPort));
            }

            using var client = new DubboClient(address, LifetimeConfiguration(root));
            foreach (string service in services)
                Assert.True(await client.ReflushProviderAsync(service));
            var connection = (MyZookeeper)typeof(DubboClient).GetField("_innerMyZookeeper",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
            var drivers = (DubboDriverCollection)typeof(DubboClient).GetField("_dubboDriverCollection",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
            // Observe the cache populated by production callbacks. Reading this cache
            // cannot reconnect, refresh discovery, or reinstall a missing watch.
            int[] Ports(string service) => drivers.Cast<DubboServiceDriver>()
                .Single(driver => driver.ServiceName == service).InnerActuatorSuites.Values
                .Select(endpoint => endpoint.EndPoint.Port).OrderBy(port => port).ToArray();

            await writer.deleteAsync(ProviderPath(services[1], initialPort));
            await EventuallyAsync(() => Ports(services[1]).Length == 0,
                "The second service must retain an empty driver before session expiration.");
            ZooKeeper originalSession = connection.zooKeeper;
            long originalSessionId = originalSession.getSessionId();
            var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void ObserveExpiration(WatchedEvent change)
            {
                if (change.getState() == Watcher.Event.KeeperState.Expired)
                    expired.TrySetResult(true);
            }

            connection.ConnectionStateChanged += ObserveExpiration;
            try
            {
                // Reattach to the existing session and close it on the server. The
                // original SDK must receive a real Expired response on reconnect.
                var takeoverWatcher = new ConnectedWatcher();
                var takeover = new ZooKeeper(address, originalSession.getSessionTimeout(), takeoverWatcher,
                    originalSessionId, originalSession.getSessionPasswd(), false);
                try
                {
                    await takeoverWatcher.Connected.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.Equal(originalSessionId, takeover.getSessionId());
                }
                finally
                {
                    await takeover.closeAsync();
                }

                await expired.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await EventuallyAsync(() => connection.IsConnected
                    && !ReferenceEquals(originalSession, connection.zooKeeper)
                    && connection.zooKeeper.getSessionId() != originalSessionId,
                    "Session expiration must establish a new connected session.");

                // No client calls after expiration: both services must receive new
                // providers through automatically restored watches, including the
                // service whose provider list was empty when the session expired.
                foreach (string service in services)
                    await CreateAsync(ProviderPath(service, replacementPort));
                await EventuallyAsync(() => Ports(services[0]).SequenceEqual(new[] { initialPort, replacementPort })
                    && Ports(services[1]).SequenceEqual(new[] { replacementPort }),
                    "The replacement session must discover changes for both services.");

                // A second change verifies that recovery also rearms one-shot watches.
                await writer.deleteAsync(ProviderPath(services[0], initialPort));
                await writer.deleteAsync(ProviderPath(services[1], replacementPort));
                await EventuallyAsync(() => Ports(services[0]).SequenceEqual(new[] { replacementPort })
                    && Ports(services[1]).Length == 0,
                    "Both restored watches must continue delivering subsequent changes.");
            }
            finally
            {
                connection.ConnectionStateChanged -= ObserveExpiration;
            }
        }
        finally
        {
            foreach (string path in createdPaths.AsEnumerable().Reverse().Distinct())
            {
                try { await writer.deleteAsync(path); }
                catch (KeeperException.NoNodeException) { }
            }
        }
    }

    private static async Task EventuallyAsync(Func<bool> condition, string failureMessage)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition() && !timeout.IsCancellationRequested)
            await Task.Delay(50);
        Assert.True(condition(), failureMessage);
    }

    private sealed class ConnectedWatcher : Watcher
    {
        internal readonly TaskCompletionSource<bool> Connected =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task process(WatchedEvent change)
        {
            if (change.getState() == Event.KeeperState.SyncConnected)
                Connected.TrySetResult(true);
            return Task.CompletedTask;
        }
    }

    [EndToEndTheory]
    [InlineData("com.example.ReleasedClient")]
    public async Task Shared_session_missing_path_watch_does_not_retain_disposed_client(string service)
    {
        string address = EndToEndTestCatalog.GetRegistryAddress(EndToEndTestCatalog.ZooKeeper);
        string root = "/dubbonet-watch-lifetime-" + Guid.NewGuid().ToString("N");
        using var keeper = new DubboClient(address, LifetimeConfiguration(root));
        Assert.False(await keeper.ReflushProviderAsync(service));
        var connectionField = typeof(DubboClient).GetField("_innerMyZookeeper",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sharedConnection = (MyZookeeper)connectionField.GetValue(keeper)!;
        ZooKeeper session = sharedConnection.zooKeeper;
        Assert.NotNull(session);

        WeakReference released = CreateDisposedClientWithMissingPathWatch(
            address, root, service, sharedConnection, connectionField);
        for (int attempt = 0; attempt < 5 && released.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(released.IsAlive);
        // The shared SDK and its outstanding one-shot watches remain alive throughout
        // collection. Reusing the same session also proves disposal did not close it.
        Assert.False(await keeper.ReflushProviderAsync(service));
        Assert.True(sharedConnection.IsConnected);
        Assert.Same(session, sharedConnection.zooKeeper);
    }

    private static DubboClient.DubboClientConf LifetimeConfiguration(string root) => new()
    {
        DubboRootPath = root,
        MetadataRootPath = root,
        ProviderDiscoveryMaxAttempts = 1
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateDisposedClientWithMissingPathWatch(
        string address, string root, string service, MyZookeeper sharedConnection, FieldInfo connectionField)
    {
        using var client = new DubboClient(address, LifetimeConfiguration(root));
        Assert.Same(sharedConnection, connectionField.GetValue(client));
        Assert.False(client.ReflushProviderAsync(service).GetAwaiter().GetResult());
        return new WeakReference(client);
    }

    [Fact]
    public async Task DirectoryDeletionAssertionIgnoresAnEarlierEmptyProviderList()
    {
        const string service = "demo.Service";
        var changes = Channel.CreateUnbounded<(int Generation, ProviderRegistrySnapshot Snapshot)>();
        var earlier = new ProviderRegistrySnapshot(service,
            Array.Empty<DubboNet.Clients.DataModle.DubboServiceEndPointInfo>(),
            ProviderRegistrySnapshotState.Empty, $"no provider endpoint in [{service}]");
        var deletion = new ProviderRegistrySnapshot(service,
            Array.Empty<DubboNet.Clients.DataModle.DubboServiceEndPointInfo>(),
            ProviderRegistrySnapshotState.Empty, $"no provider in [{service}]");
        changes.Writer.TryWrite((0, deletion)); // delayed callback from an earlier missing-directory phase
        changes.Writer.TryWrite((1, earlier)); // current phase, but only the provider list was empty
        changes.Writer.TryWrite((1, deletion));

        Assert.Same(deletion, await NextSnapshotAsync(changes.Reader, ProviderRegistrySnapshotState.Empty,
            snapshot => snapshot.ErrorInfo == $"no provider in [{service}]", minimumGeneration: 1));
        Assert.False(changes.Reader.TryRead(out _));
    }

    private static async Task<ProviderRegistrySnapshot> NextSnapshotAsync(
        ChannelReader<(int Generation, ProviderRegistrySnapshot Snapshot)> changes, ProviderRegistrySnapshotState state,
        Func<ProviderRegistrySnapshot, bool>? matches = null, int minimumGeneration = 0)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var change = await changes.ReadAsync(timeout.Token);
            if (change.Generation < minimumGeneration) continue;
            ProviderRegistrySnapshot snapshot = change.Snapshot;
            if (snapshot.State == state && (matches == null || matches(snapshot))) return snapshot;
            Assert.True(snapshot.IsUsable, snapshot.ErrorInfo);
        }
    }

    private sealed class PassiveWatcher : Watcher
    {
        public override Task process(WatchedEvent @event) => Task.CompletedTask;
    }
}

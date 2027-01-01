namespace OnvifWebhookBridge.Tests.Onvif
{
    using OnvifWebhookBridge.Dispatch;
    using OnvifWebhookBridge.Events;
    using OnvifWebhookBridge.Onvif;
    using OnvifWebhookBridge.Rules;
    using System.Collections.Concurrent;
    using Xunit;

    [Trait("Category", "Unit")]
    public sealed class LifecycleTests
    {
        [Fact]
        public void RebootConfirmationIsExactAndSoapFaultTextIsNeverExposed()
        {
            Assert.True(CameraSubscriptionWorker.RebootConfirmationMatches("Synthetic Camera", "Synthetic Camera"));
            Assert.False(CameraSubscriptionWorker.RebootConfirmationMatches("Synthetic Camera", "synthetic camera"));
            var summary = CameraSubscriptionWorker.SafeFailure(new InvalidOperationException("password=seed-secret http://private.invalid"));
            Assert.Equal("failed: ONVIF operation error", summary);
            Assert.DoesNotContain("seed-secret", summary, StringComparison.Ordinal);
            Assert.Equal("failed: timed out", CameraSubscriptionWorker.SafeFailure(new TimeoutException("private")));
            Assert.Equal("failed: SOAP fault", CameraSubscriptionWorker.SafeFailure(new SharpOnvifCommon.Xml.SoapFaultException("seed-secret")));
        }

        [Fact]
        public async Task ConnectivityProbeValidatesReferencesAndAlwaysReportsCleanup()
        {
            Assert.Equal("http://synthetic.invalid/sub", SubscriptionReferenceValidator.Validate("http://synthetic.invalid/sub", 0));
            Assert.Throws<InvalidOperationException>(() => SubscriptionReferenceValidator.Validate("http://synthetic.invalid/sub", 1));
            Assert.Throws<InvalidOperationException>(() => SubscriptionReferenceValidator.Validate(null, 0));

            var unsupported = new FakeProbe(new("http://synthetic.invalid/sub", 1));
            var result = await ConnectivityProbe.Run(unsupported, default);
            Assert.Equal("succeeded", result.Discovery);
            Assert.Equal("failed: unsupported subscription reference", result.Subscribe);
            Assert.Equal("not run", result.Poll);
            Assert.Equal("succeeded", result.Unsubscribe);
            Assert.Equal(1, unsupported.UnsubscribeCount);
            Assert.Equal(0, unsupported.PollCount);

            using var cancellation = new CancellationTokenSource();
            var cancelledPoll = new FakeProbe(new("http://synthetic.invalid/sub", 0)) { CancelOnPoll = cancellation };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConnectivityProbe.Run(cancelledPoll, cancellation.Token));
            Assert.Equal(1, cancelledPoll.UnsubscribeCount);

            var cleanupFailure = new FakeProbe(new("http://synthetic.invalid/sub", 0)) { FailCleanup = true };
            result = await ConnectivityProbe.Run(cleanupFailure, default);
            Assert.Equal("succeeded", result.Poll);
            Assert.Equal("failed: ONVIF operation error", result.Unsubscribe);
        }

        [Fact]
        public async Task RebootExecutorDoesNotRetryAndReportsAcknowledgementAndAmbiguity()
        {
            var calls = 0;
            using var cancellation = new CancellationTokenSource();
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = RebootExecutor.Run(_ => { Interlocked.Increment(ref calls); sent.SetResult(); return new TaskCompletionSource<SharpOnvifClient.DeviceMgmt.SystemRebootResponse>().Task; },
                static () => true,
                cancellation.Token, TimeSpan.FromSeconds(5));
            await sent.Task;
            cancellation.Cancel();
            Assert.Equal("ambiguous", (await pending).Outcome);
            Assert.Equal(1, calls);

            using var alreadyCancelled = new CancellationTokenSource();
            alreadyCancelled.Cancel();
            var notSent = await RebootExecutor.Run(_ => { calls++; return Task.FromResult(new SharpOnvifClient.DeviceMgmt.SystemRebootResponse()); },
                static () => true,
                alreadyCancelled.Token, TimeSpan.FromSeconds(1));
            Assert.Equal("not-sent", notSent.Outcome);
            Assert.Equal(1, calls);

            var acknowledged = await RebootExecutor.Run(_ => Task.FromResult(new SharpOnvifClient.DeviceMgmt.SystemRebootResponse("Rebooting")),
                static () => true,
                default, TimeSpan.FromSeconds(1));
            Assert.Equal("acknowledged", acknowledged.Outcome);
            Assert.Contains("not verified", acknowledged.Message, StringComparison.OrdinalIgnoreCase);

            var fault = await RebootExecutor.Run(_ => Task.FromException<SharpOnvifClient.DeviceMgmt.SystemRebootResponse>(
                new SharpOnvifCommon.Xml.SoapFaultException("synthetic fault")), static () => true, default, TimeSpan.FromSeconds(1));
            Assert.Equal("rejected", fault.Outcome);
            var timeoutSource = new TaskCompletionSource<SharpOnvifClient.DeviceMgmt.SystemRebootResponse>();
            var timeout = await RebootExecutor.Run(_ => timeoutSource.Task, static () => true,
                default, TimeSpan.FromMilliseconds(20));
            Assert.Equal("ambiguous", timeout.Outcome);

            var lateFaultObserved = new TaskCompletionSource<SharpOnvifClient.DeviceMgmt.SystemRebootResponse>();
            var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RebootExecutor.ObserveLateFault(lateFaultObserved.Task, () => observed.TrySetResult());
            var late = RebootExecutor.Run(_ => lateFaultObserved.Task, static () => true,
                default, TimeSpan.FromMilliseconds(20));
            Assert.Equal("ambiguous", (await late).Outcome);
            lateFaultObserved.SetException(new InvalidOperationException("synthetic late fault"));
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(1));

            var sends = 0;
            var stale = await RebootExecutor.Run(_ => { sends++; return Task.FromResult(new SharpOnvifClient.DeviceMgmt.SystemRebootResponse()); },
                static () => false, default, TimeSpan.FromSeconds(1));
            Assert.Equal("stale", stale.Outcome);
            Assert.Equal(0, sends);
        }

        [Fact]
        public void RecoveryClearsActiveFailureButKeepsHistoricalDetails()
        {
            var failed = CameraStatusTransitions.Failed(new("synthetic-camera"), DateTimeOffset.UnixEpoch,
                "CreatePullPointSubscription", "SOAP fault.");
            Assert.True(failed.ActiveFailure);
            var recovered = CameraStatusTransitions.Recovered(failed);
            Assert.False(recovered.ActiveFailure);
            Assert.Equal(0, recovered.Failures);
            Assert.Equal(failed.LastFailure, recovered.LastFailure);
            Assert.Equal("CreatePullPointSubscription", recovered.FailingOperation);
            Assert.Equal("SOAP fault.", recovered.FailureSummary);
        }

        [Fact]
        public void DiscoveryAndEventChannelContactRemainDistinctFromLegacyContact()
        {
            var initial = new CameraStatus("synthetic-camera");
            var discovered = CameraStatusTransitions.DiscoveryContact(initial, DateTimeOffset.UnixEpoch);
            var polled = CameraStatusTransitions.EventChannelContact(discovered, DateTimeOffset.UnixEpoch.AddMinutes(1));
            Assert.Equal(DateTimeOffset.UnixEpoch, polled.LastDiscoveryContact);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(1), polled.LastEventContact);
            Assert.Equal(polled.LastEventContact, polled.LastContact);
            var subscribed = CameraStatusTransitions.GeneralContact(discovered, DateTimeOffset.UnixEpoch.AddSeconds(30));
            Assert.Equal(DateTimeOffset.UnixEpoch, subscribed.LastDiscoveryContact);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(30), subscribed.LastContact);
        }

        private sealed class FakeProbe(ProbeSubscription subscription) : IConnectivityProbeClient
        {
            public int PollCount
            {
                get; private set;
            }
            public int UnsubscribeCount
            {
                get; private set;
            }
            public bool FailCleanup
            {
                get; init;
            }
            public CancellationTokenSource? CancelOnPoll
            {
                get; init;
            }
            public Task Discover(CancellationToken token) => Task.CompletedTask;
            public Task<ProbeSubscription> Subscribe(CancellationToken token) => Task.FromResult(subscription);
            public Task Poll(string address, CancellationToken token)
            {
                PollCount++;
                if (CancelOnPoll is not null)
                {
                    CancelOnPoll.Cancel();
                    return Task.FromCanceled(token);
                }
                return Task.CompletedTask;
            }
            public Task Unsubscribe(string address, CancellationToken token)
            {
                UnsubscribeCount++;
                return FailCleanup ? Task.FromException(new InvalidOperationException("synthetic cleanup")) : Task.CompletedTask;
            }
            public void Dispose()
            {
            }
        }

        [Fact]
        public void LeaseAndBackoffBudgetsAreBounded()
        {
            var now = DateTime.UnixEpoch;
            Assert.Throws<InvalidOperationException>(() => SubscriptionTiming.Lease(now, now.AddSeconds(-1)));
            Assert.Throws<InvalidOperationException>(() => SubscriptionTiming.Lease(now, now.AddSeconds(1)));
            Assert.Equal(120, SubscriptionTiming.Lease(now, now.AddSeconds(120)));
            Assert.True(SubscriptionTiming.Renew(30));
            Assert.False(SubscriptionTiming.Renew(31));
            for (var remaining = 31; remaining <= 120; remaining++)
            {
                Assert.True(SubscriptionTiming.PollSeconds(remaining) + 10 < remaining);
            }
            Assert.Equal(20, SubscriptionTiming.PollSeconds(double.MaxValue));
            Assert.Equal(TimeSpan.FromSeconds(.75), SubscriptionTiming.Backoff(1, 0));
            Assert.Equal(TimeSpan.FromSeconds(1), SubscriptionTiming.Backoff(1, 1));
            Assert.Equal(TimeSpan.FromSeconds(22.5), SubscriptionTiming.Backoff(int.MaxValue, 0));
            Assert.Equal(TimeSpan.FromSeconds(30), SubscriptionTiming.Backoff(int.MaxValue, 1));
        }

        [Fact]
        public async Task ReconciliationJoinsCleanupBeforeReplacementAndStopsAllWorkers()
        {
            var pipeline = CreatePipeline();
            var a = new CameraConfiguration("a", "Synthetic A", "http://synthetic.invalid/a");
            var b = a with
            {
                Id = "b"
            };
            var started = new ConcurrentQueue<CameraConfiguration>();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var replaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = new ConcurrentDictionary<string, int>();
            var maximum = new ConcurrentDictionary<string, int>();
            async Task Run(CameraConfiguration c, Action<CameraStatus> report, CancellationToken token)
            {
                var count = active.AddOrUpdate(c.Id, 1, (_, n) => n + 1);
                maximum.AddOrUpdate(c.Id, count, (_, n) => Math.Max(n, count));
                started.Enqueue(c);
                report(new(c.Id, "Subscribed"));
                if (started.Count == 2)
                {
                    both.TrySetResult();
                }
                if (c.Name == "Edited")
                {
                    replaced.TrySetResult();
                }
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                if (c.Id == "a" && c.Name != "Edited")
                {
                    cancelled.TrySetResult();
                    await cleanup.Task;
                }
                active.AddOrUpdate(c.Id, 0, (_, n) => n - 1);
            }
            pipeline.ConfigureCameras([a, b], []);
            using var supervisor = new CameraSupervisor(pipeline, Run);
            await supervisor.StartAsync(default);
            await both.Task.WaitAsync(TimeSpan.FromSeconds(5));
            pipeline.ConfigureCameras([a with { Name = "Edited" }, b], []);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(replaced.Task.IsCompleted);
            Assert.Equal(1, active["b"]);
            // Rapid changes while cleanup is blocked are coalesced to the newest snapshot.
            pipeline.ConfigureCameras([a with { Name = "Discarded" }, b], []);
            pipeline.ConfigureCameras([a with { Name = "Edited" }, b], []);
            cleanup.SetResult();
            await replaced.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, started.Count);
            Assert.All(maximum.Values, n => Assert.Equal(1, n));
            await supervisor.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(active.Values, n => Assert.Equal(0, n));
        }

        [Fact]
        public void CameraRevisionsAreIndependentAndRecreationCannotReviveStalePulls()
        {
            var history = new EventHistory();
            var pipeline = new CameraPipeline(new(history), static (_, _) => false, TimeProvider.System);
            var a = new CameraConfiguration("camera", "Synthetic", "http://synthetic.invalid/a");
            var b = a with
            {
                Id = "b"
            };
            var action = new HttpAction("http://destination.invalid");
            ActionRule[] rules = [new(new("a", a.Id, "topic", Enabled: true), action), new(new("b", b.Id, "topic", Enabled: true), action)];
            pipeline.ConfigureCameras([a, b], rules);
            var old = pipeline.Cameras.Single(c => c.Id == a.Id);
            pipeline.ConfigureCameras([a with { Password = "synthetic", Username = "synthetic" }, b], rules);
            pipeline.ConfigureCameras([b], [rules[1]]);
            pipeline.ConfigureCameras([a, b], rules);
            Assert.False(pipeline.IsCurrentCamera(old));
            var notification = Events.Phase2Tests.Event("true") with
            {
                Topic = "topic"
            };
            Assert.All(pipeline.Process(notification, old), d => Assert.Equal(DecisionKind.Disabled, d.Kind));
            Assert.Single(history.Snapshot());
            Assert.Throws<ArgumentException>(() => pipeline.ConfigureCameras(Enumerable.Repeat(a, 65), []));
            Assert.Equal(2, pipeline.Cameras.Count);
        }

        private static CameraPipeline CreatePipeline() => new(new(new EventHistory()), static (_, _) => false, TimeProvider.System);

        [Fact]
        public void SubscriptionEpochResetIsPerCameraAndPreservesCooldown()
        {
            using var dispatcher = new HttpActionDispatcher(new NoNetworkFactory(), TimeProvider.System);
            var pipeline = new CameraPipeline(new(new EventHistory()), dispatcher.TrySubmit, TimeProvider.System);
            var a = new CameraConfiguration("camera", "Synthetic A", "http://synthetic.invalid/a");
            var b = a with
            {
                Id = "b"
            };
            var condition = new FieldCondition(FieldSection.Data, "Flag", "true", ComparisonMode.Boolean);
            ActionRule Rule(string id, string camera) => new(new(id, camera, "topic", condition, true,
                OccurrenceMode.Transition, TimeSpan.FromMinutes(1)), new("http://destination.invalid"));
            pipeline.ConfigureCameras([a, b], [Rule("a", a.Id), Rule("b", b.Id)]);
            var current = pipeline.Cameras.Single(c => c.Id == a.Id);
            var no = Events.Phase2Tests.Event("false") with
            {
                Topic = "topic"
            };
            var yes = Events.Phase2Tests.Event("true") with
            {
                Topic = "topic"
            };
            // Use the fixture's generic field name explicitly.
            no = no with
            {
                Data = [new("SimpleItem", "Flag", "false", "")]
            };
            yes = yes with
            {
                Data = [new("SimpleItem", "Flag", "true", "")]
            };
            pipeline.Process(no);
            pipeline.Process(no with
            {
                CameraId = b.Id
            });
            Assert.Equal(DecisionKind.Accepted, pipeline.Process(yes)[0].Kind);
            Assert.Equal(DecisionKind.Accepted, pipeline.Process(yes with
            {
                CameraId = b.Id
            })[1].Kind);
            pipeline.ResetEpoch(current);
            Assert.Equal(DecisionKind.Baseline, pipeline.Process(yes)[0].Kind);
            Assert.Equal(DecisionKind.Unchanged, pipeline.Process(yes with
            {
                CameraId = b.Id
            })[1].Kind);
            pipeline.Process(no);
            Assert.Equal(DecisionKind.Cooldown, pipeline.Process(yes)[0].Kind);
        }
        private sealed class NoNetworkFactory : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => throw new InvalidOperationException("Synthetic transport.");
        }
    }
}

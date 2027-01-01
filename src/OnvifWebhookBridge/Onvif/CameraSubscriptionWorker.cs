namespace OnvifWebhookBridge.Onvif
{
    using OnvifWebhookBridge.Dispatch;
    using OnvifWebhookBridge.Events;
    using SharpOnvifClient;
    using SharpOnvifClient.Events;
    using SharpOnvifCommon.Security;
    using SharpOnvifCommon.Soap;
    using System.Net;

    // One sequential session per supervisor entry. Reuses the phase 3 path and shared renewal adapter.
    public sealed class CameraSubscriptionWorker(CameraPipeline pipeline, EventNormalizer normalizer, TimeProvider clock,
        ILogger<CameraSubscriptionWorker> logger)
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> LastLog = new(StringComparer.Ordinal);
        internal static async Task<Web.ConnectivityView> TestConnectivity(CameraConfiguration camera, CancellationToken token)
        {
            var authentication = new OnvifAuthenticationSettings(string.IsNullOrEmpty(camera.Username)
                ? DigestAuthentication.None : DigestAuthentication.HttpDigest | DigestAuthentication.WsUsernameToken);
            using var client = new BoundedClient(camera, authentication);
            using var abort = token.Register(client.Dispose);
            string discovery = "failed";
            string subscribe = "not run";
            string poll = "not run";
            string unsubscribe = "not run";
            string? address = null;
            try
            {
                await Call(client.GetServicesAsync(), client, token, 10);
                discovery = "succeeded";
                try
                {
                    var subscription = await Call(client.PullPointSubscribeAsync(120), client, token, 10);
                    address = subscription.SubscriptionReference?.Address?.Value;
                    if (string.IsNullOrWhiteSpace(address))
                    {
                        subscribe = "failed: missing subscription reference";
                    }
                    else
                    {
                        subscribe = "succeeded";
                        try
                        {
                            _ = await Call(client.PullPointPullMessagesAsync(address, 1, 1), client, token, 12);
                            poll = "succeeded";
                        }
                        catch (Exception e) { poll = SafeFailure(e); }
                    }
                }
                catch (Exception e) { subscribe = SafeFailure(e); }
            }
            catch (Exception e) { discovery = SafeFailure(e); }
            finally
            {
                if (address is not null)
                {
                    using var cleanup = new BoundedClient(camera, authentication);
                    try
                    {
                        await Call(cleanup.PullPointUnsubscribeAsync(address), cleanup, CancellationToken.None, 3);
                        unsubscribe = "succeeded";
                    }
                    catch (Exception e) { unsubscribe = SafeFailure(e); }
                }
            }
            var reachable = discovery == "succeeded" && subscribe == "succeeded" && poll == "succeeded";
            return new(reachable, reachable ? "Event-channel probe completed." : "One or more probe steps failed.", discovery, subscribe, poll, unsubscribe);
        }

        internal static string SafeFailure(Exception error) => error is TimeoutException or TaskCanceledException
            ? "failed: timed out" : error.GetType().Name.Contains("Fault", StringComparison.OrdinalIgnoreCase)
                ? "failed: SOAP fault" : "failed: ONVIF operation error";

        internal static string SafeFaultCode(Exception error)
        {
            if (error is not SharpOnvifCommon.Xml.SoapFaultException fault)
                return "unknown";
            var code = fault.Fault?.Subcode ?? fault.Fault?.Code;
            if (string.IsNullOrWhiteSpace(code))
                return "unknown";
            var safe = new string(code.Where(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '_' or '-' or '.').Take(96).ToArray());
            return safe.Length == 0 ? "unknown" : safe;
        }

        internal static bool RebootConfirmationMatches(string cameraName, string confirmation) =>
            string.Equals(cameraName, confirmation, StringComparison.Ordinal);

        internal static async Task<Web.RebootView> Reboot(CameraConfiguration camera, CancellationToken token)
        {
            var authentication = new OnvifAuthenticationSettings(string.IsNullOrEmpty(camera.Username)
                ? DigestAuthentication.None : DigestAuthentication.HttpDigest | DigestAuthentication.WsUsernameToken);
            var settings = new OnvifClientSettings
            {
                Credentials = string.IsNullOrEmpty(camera.Username) ? null : new NetworkCredential(camera.Username, camera.Password),
                Authentication = authentication,
                Timeout = TimeSpan.FromSeconds(10),
                MaxResponseContentBytes = 1024 * 1024,
                Transport = HttpActionDispatcher.CreateHandler()
            };
            using var client = new SharpOnvifClient.DeviceMgmt.DeviceClient(camera.Endpoint, settings);
            using var abort = token.Register(client.Dispose);
            try
            {
                _ = await client.GetCapabilitiesAsync([SharpOnvifCommon.Onvif.CapabilityCategory.Device], token)
                    .WaitAsync(TimeSpan.FromSeconds(10), token);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return new("ambiguous", "unknown", "Could not verify device capabilities; reboot was not sent.");
            }
            try
            {
                _ = await client.SystemRebootAsync(token).WaitAsync(TimeSpan.FromSeconds(10), token);
                return new("accepted", "unknown", "The camera accepted the reboot request; this response does not establish future support.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                return e.GetType().Name.Contains("Fault", StringComparison.OrdinalIgnoreCase)
                    ? new("rejected", "unknown", "The camera rejected the reboot request.")
                    : new("ambiguous", "unknown", "The reboot outcome is unclear; no automatic retry was made.");
            }
        }

        public async Task Run(CameraConfiguration camera, Action<CameraStatus> report, CancellationToken token)
        {
            var status = new CameraStatus(camera.Id, "Connecting");
            string? pendingCleanup = null;
            string operation = "GetServices";
            void State(string state)
            {
                status = status with
                {
                    State = state
                };
                report(status);
            }
            try
            {
                while (!token.IsCancellationRequested && pipeline.IsCurrentCamera(camera))
                {
                    var authentication = new OnvifAuthenticationSettings(string.IsNullOrEmpty(camera.Username)
                        ? DigestAuthentication.None : DigestAuthentication.HttpDigest | DigestAuthentication.WsUsernameToken);
                    using var client = new BoundedClient(camera, authentication);
                    // Convenience APIs have no cancellation parameter: dispose aborts their transport.
                    using var abort = token.Register(client.Dispose);
                    string? address = null;
                    try
                    {
                        State("Connecting");
                        operation = "GetServices";
                        await Call(client.GetServicesAsync(), client, token, 10);
                        status = status with
                        {
                            LastContact = clock.GetUtcNow()
                        };
                        report(status);
                        if (pendingCleanup is not null)
                        {
                            // A peer may have been offline throughout the previous bounded cleanup.
                            // Retry its last known address once after discovery, before creating another lease.
                            using var retryCleanup = new BoundedClient(camera, authentication);
                            try
                            {
                                await Call(retryCleanup.PullPointUnsubscribeAsync(pendingCleanup), retryCleanup, token, 3);
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch (Exception) { } // Already expired/removed or still unavailable: best effort only.
                            pendingCleanup = null;
                        }
                        operation = "CreatePullPointSubscription";
                        var began = clock.GetTimestamp();
                        var subscription = await Call(client.PullPointSubscribeAsync(120), client, token, 10);
                        address = subscription.SubscriptionReference?.Address?.Value;
                        if (string.IsNullOrEmpty(address) || (subscription.SubscriptionReference?.ReferenceParameters?.Any?.Length ?? 0) > 0)
                        {
                            throw new InvalidOperationException("Unsupported subscription reference.");
                        }
                        using var manager = new SubscriptionManagerClient(address, new OnvifClientSettings
                        {
                            Credentials = string.IsNullOrEmpty(camera.Username) ? null : new NetworkCredential(camera.Username, camera.Password),
                            Authentication = new AddressedAuthentication(authentication, address),
                            Timeout = TimeSpan.FromSeconds(10),
                            MaxResponseContentBytes = 1024 * 1024,
                            Transport = HttpActionDispatcher.CreateHandler()
                        });
                        var lease = SubscriptionTiming.Lease(subscription.CurrentTime, subscription.TerminationTime);
                        var leaseStarted = began;
                        var sessionStarted = began;
                        pipeline.ResetEpoch(camera);
                        status = status with
                        {
                            Epoch = status.Epoch + 1,
                            LastContact = clock.GetUtcNow()
                        };
                        State("Subscribed");
                        while (!token.IsCancellationRequested && pipeline.IsCurrentCamera(camera))
                        {
                            var remaining = lease - clock.GetElapsedTime(leaseStarted).TotalSeconds;
                            if (remaining <= 0)
                            {
                                throw new InvalidOperationException("Expired lease.");
                            }
                            if (SubscriptionTiming.Renew(remaining))
                            {
                                began = clock.GetTimestamp();
                                using var renewalDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                                renewalDeadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(10, remaining)));
                                operation = "Renew";
                                var renewed = await manager.RenewAsync(new RenewRequest { TerminationTime = "PT120S" }, renewalDeadline.Token);
                                lease = SubscriptionTiming.Lease(renewed.CurrentTime, renewed.TerminationTime);
                                leaseStarted = began;
                                remaining = lease - clock.GetElapsedTime(leaseStarted).TotalSeconds;
                                status = status with
                                {
                                    LastContact = clock.GetUtcNow()
                                };
                                report(status);
                                // A short lease cannot accommodate a long poll with transport headroom.
                                if (remaining <= 20)
                                {
                                    throw new InvalidOperationException("Unusable renewed lease.");
                                }
                            }
                            var timeout = SubscriptionTiming.PollSeconds(remaining);
                            began = clock.GetTimestamp();
                            operation = "PullMessages";
                            var batch = await Call(client.PullPointPullMessagesAsync(address, timeout, 100), client, token,
                                Math.Min(timeout + 10, remaining));
                            status = status with
                            {
                                LastContact = clock.GetUtcNow()
                                ,
                                LastEventContact = clock.GetUtcNow()
                            };
                            foreach (var notification in batch.NotificationMessage ?? [])
                            {
                                var received = clock.GetUtcNow();
                                pipeline.Process(normalizer.Normalize(notification, camera.Id, camera.Name, received), camera);
                                status = status with
                                {
                                    LastEvent = received
                                };
                            }
                            // Empty responses still establish successful contact. Repeated early faults must retain backoff.
                            if (clock.GetElapsedTime(sessionStarted) >= TimeSpan.FromSeconds(30))
                            {
                                var recovered = status.Failures > 0;
                                status = status with
                                {
                                    Failures = 0,
                                    FailureSummary = null
                                };
                                if (recovered)
                                    logger.LogInformation("ONVIF recovery camera={CameraId} operation={Operation} outcome={Outcome}", camera.Id, operation, "event-poll-succeeded");
                            }
                            report(status);
                            // Validate returned timing even when expired; never silently keep the old lease.
                            lease = SubscriptionTiming.Lease(batch.CurrentTime, batch.TerminationTime);
                            leaseStarted = began;
                            if (clock.GetElapsedTime(began) < TimeSpan.FromMilliseconds(250))
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(250), clock, token);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (Exception error)
                    {
                        BridgeMetrics.SubscriptionFailures.Add(1);
                        status = status with
                        {
                            Failures = Math.Min(status.Failures + 1, 32),
                            LastFailure = clock.GetUtcNow(),
                            FailingOperation = operation,
                            FailureStatus = null,
                            FailureSummary = error is TimeoutException ? "Operation timed out." : error is SharpOnvifCommon.Xml.SoapFaultException
                                ? "SOAP fault." : "ONVIF operation failed."
                        };
                        var now = clock.GetTimestamp();
                        if (LastLog.AddOrUpdate(camera.Id, now, (_, previous) =>
                            clock.GetElapsedTime(previous, now) >= TimeSpan.FromMinutes(1) ? now : previous) == now)
                        {
                            logger.LogWarning("ONVIF failure camera={CameraId} operation={Operation} status={HttpStatus} fault={SoapFault} category={Category}",
                                camera.Id, operation, "unknown", SafeFaultCode(error), status.FailureSummary);
                        }
                        State(status.Failures >= 3 ? "Error" : "Reconnecting");
                    }
                    finally
                    {
                        client.Dispose();
                        if (address is not null)
                        {
                            // Independent transport: cancellation has already disposed the polling client.
                            using var cleanup = new BoundedClient(camera, authentication);
                            try
                            {
                                operation = "Unsubscribe";
                                await Call(cleanup.PullPointUnsubscribeAsync(address), cleanup, CancellationToken.None, 3);
                            }
                            catch { pendingCleanup = address; }
                        }
                    }
                    if (!token.IsCancellationRequested && pipeline.IsCurrentCamera(camera))
                    {
                        await Task.Delay(SubscriptionTiming.Backoff(status.Failures, Random.Shared.NextDouble()), clock, token);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { State("Stopped"); }
        }

        // Pinned 0.11.2 protected settings are copied to generated clients, including pull clients.
        private sealed class BoundedClient : SimpleOnvifClient
        {
            public BoundedClient(CameraConfiguration camera, OnvifAuthenticationSettings authentication)
                : base(camera.Endpoint, camera.Username!, camera.Password!, authentication)
            {
                _settings.MaxResponseContentBytes = 1024 * 1024;
                _settings.Timeout = TimeSpan.FromSeconds(10);
                // Version-matched settings copy Transport to discovery/pull clients. DNS is checked
                // at connection time, redirects/proxies are disabled and TLS validation is retained.
                _settings.Transport = HttpActionDispatcher.CreateHandler();
            }
        }

        private static async Task<T> Call<T>(Task<T> operation, IDisposable client, CancellationToken token, double seconds)
        {
            try
            {
                return await operation.WaitAsync(TimeSpan.FromSeconds(seconds), token);
            }
            catch
            {
                client.Dispose();
                _ = operation.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
        }
    }
}

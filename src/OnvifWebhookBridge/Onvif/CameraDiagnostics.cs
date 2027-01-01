namespace OnvifWebhookBridge.Onvif
{
    using SharpOnvifClient.DeviceMgmt;

    internal sealed record ProbeSubscription(string? Address, int ReferenceParameterCount);

    internal interface IConnectivityProbeClient : IDisposable
    {
        Task Discover(CancellationToken token);
        Task<ProbeSubscription> Subscribe(CancellationToken token);
        Task Poll(string address, CancellationToken token);
        Task Unsubscribe(string address, CancellationToken token);
    }

    internal static class SubscriptionReferenceValidator
    {
        public static string Validate(string? address, int referenceParameterCount)
        {
            if (string.IsNullOrWhiteSpace(address) || referenceParameterCount != 0)
                throw new InvalidOperationException("Unsupported subscription reference.");
            return address;
        }
    }

    internal static class ConnectivityProbe
    {
        public static async Task<OnvifWebhookBridge.Web.ConnectivityView> Run(IConnectivityProbeClient client, CancellationToken token)
        {
            using (client)
            {
                var discovery = "failed";
                var subscribe = "not run";
                var poll = "not run";
                var unsubscribe = "not run";
                string? address = null;
                try
                {
                    await client.Discover(token);
                    discovery = "succeeded";
                    try
                    {
                        var subscription = await client.Subscribe(token);
                        address = subscription.Address;
                        try
                        {
                            address = SubscriptionReferenceValidator.Validate(address, subscription.ReferenceParameterCount);
                            subscribe = "succeeded";
                        }
                        catch (InvalidOperationException) { subscribe = "failed: unsupported subscription reference"; }
                        if (subscribe == "succeeded")
                        {
                            try
                            {
                                await client.Poll(address!, token);
                                poll = "succeeded";
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch (Exception e) { poll = SafeFailure(e); }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception e) { subscribe = SafeFailure(e); }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception e) { discovery = SafeFailure(e); }
                finally
                {
                    if (!string.IsNullOrWhiteSpace(address))
                    {
                        try
                        {
                            await client.Unsubscribe(address, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
                            unsubscribe = "succeeded";
                        }
                        catch (Exception e) { unsubscribe = SafeFailure(e); }
                    }
                }
                var reachable = discovery == "succeeded" && subscribe == "succeeded" && poll == "succeeded";
                return new(reachable, reachable ? "Event-channel probe completed." : "One or more probe steps failed.",
                    discovery, subscribe, poll, unsubscribe);
            }
        }

        private static string SafeFailure(Exception error) => error is TimeoutException or TaskCanceledException
            ? "failed: timed out" : error is SharpOnvifCommon.Xml.SoapFaultException
                ? "failed: SOAP fault" : "failed: ONVIF operation error";
    }

    internal static class RebootExecutor
    {
        public static async Task<OnvifWebhookBridge.Web.RebootView> Run(
            Func<CancellationToken, Task<SystemRebootResponse>> send, Func<bool> configurationIsCurrent,
            CancellationToken callerToken, TimeSpan timeout)
        {
            if (callerToken.IsCancellationRequested)
                return new("not-sent", "unknown", "The request was cancelled before submission.");
            if (!configurationIsCurrent())
                return new("stale", "unknown", "Configuration changed before submission; no reboot was sent.");
            Task<SystemRebootResponse>? operation = null;
            try
            {
                operation = send(callerToken);
                _ = await operation.WaitAsync(timeout, callerToken);
                return new("acknowledged", "unknown", "The camera acknowledged the request; reboot completion was not verified.");
            }
            catch (SharpOnvifCommon.Xml.SoapFaultException)
            {
                return new("rejected", "unknown", "The camera rejected the reboot request.");
            }
            catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
            {
                return new("ambiguous", "unknown", "The request may have reached the camera; no retry was made.");
            }
            catch (TimeoutException)
            {
                return new("ambiguous", "unknown", "The response timed out; no retry was made.");
            }
            catch
            {
                return new("ambiguous", "unknown", "The outcome is unclear; no retry was made.");
            }
            finally
            {
                if (operation is { IsFaulted: true } or { IsCompleted: false })
                {
                    ObserveLateFault(operation);
                }
            }
        }

        internal static void ObserveLateFault(Task operation, Action? observed = null)
        {
            _ = operation.ContinueWith(task =>
            {
                _ = task.Exception;
                observed?.Invoke();
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    internal static class CameraStatusTransitions
    {
        public static CameraStatus DiscoveryContact(CameraStatus current, DateTimeOffset at) =>
            current with
            {
                LastContact = at,
                LastDiscoveryContact = at
            };

        public static CameraStatus GeneralContact(CameraStatus current, DateTimeOffset at) => current with { LastContact = at };

        public static CameraStatus EventChannelContact(CameraStatus current, DateTimeOffset at) =>
            current with
            {
                LastContact = at,
                LastEventContact = at
            };

        public static CameraStatus Failed(CameraStatus current, DateTimeOffset at, string operation, string summary) => current with
        {
            Failures = Math.Min(current.Failures + 1, 32),
            LastFailure = at,
            FailingOperation = operation,
            FailureSummary = summary,
            ActiveFailure = true
        };

        public static CameraStatus Recovered(CameraStatus current) => current with { Failures = 0, ActiveFailure = false };
    }
}

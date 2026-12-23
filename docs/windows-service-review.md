# Windows service review

Review date: 2026-10-18.

## Runtime and evidence

The primary runtime for this review is `LGSBackgroundService.exe`, started by the Windows Service Control Manager (SCM). Its [entry point](../LGSBackgroundService/Program.cs) registers `AddWindowsService`, the native HID helper manager, the G Hub manager, and the shared-memory publisher. It exports device data through `Global\LGS_Devices`.

`LGSTrayUI` is a separate desktop application with its own collectors, HTTP listener, and shared-memory publisher. The service entry point does not register the tray controls, `HttpServer`, or the UI device collection. Findings about those components remain in the [initial mixed-runtime review](code-review-improvements.md) and are outside the service's active runtime.

Evidence consists of static inspection, previously completed read-only MSBuild property evaluation, .NET 10 implementation sources, and Websocket.Client 5.5.1 implementation sources. No build, publishing, service installation, service start/stop, account-permission, or hardware tests were performed. Runtime outcomes are inferred from the code. Deployment-dependent risks are labeled explicitly. No source code was changed.

## High-priority findings

- [ ] **WS-01: Publish a runnable native helper with the service.**

  **Confirmed configuration issue.** [LGsTrayHidManager.cs](../LGSTrayCore/Managers/LGsTrayHidManager.cs) launches `LGSTrayHID.exe` from `AppContext.BaseDirectory`. Read-only MSBuild evaluation previously confirmed that [LGSTrayHID.csproj](../LGSTrayHID/LGSTrayHID.csproj) evaluates to `OutputType=Library`, including under its standalone publish profile. A project reference to that library does not establish the executable deployment contract required by the launcher.

  Configure the helper as an executable and explicitly include its executable, runtime files, native DLL, and configuration in the service package. Verify the package on a clean Windows machine using the intended service account.

- [ ] **WS-02: Load and validate service configuration explicitly.**

  **Confirmed code issue.** [Program.cs](../LGSBackgroundService/Program.cs) creates an empty host, ignores `args`, and adds no application configuration providers. Consequently, [AddIDeviceManager](../LGSTrayCore/IServiceExtension.cs) falls back to enabling both managers. The checked-in service `appsettings.json` is not automatically loaded, and the UI's TOML settings do not configure the service process.

  Define the service configuration source, command-line behavior, manager defaults, and startup validation. The helper separately requires `appsettings.toml` in [its entry point](../LGSTrayHID/Program.cs); the current service project has no explicit item supplying that TOML file. Include it or pass a defined configuration path/settings contract to the helper.

  Do not diagnose a System32 lookup failure solely from the relative TOML filename: the inspected .NET 10 empty-host implementation supplies an application-base-directory file provider. See [.NET host initialization](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Microsoft.Extensions.Hosting/src/HostApplicationBuilder.cs) and [content-root resolution](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Microsoft.Extensions.Hosting/src/HostBuilder.cs).

- [ ] **WS-03: Supervise helper failure and expose it to service recovery.**

  **Confirmed code issue.** [LGsTrayHidManager.cs](../LGSTrayCore/Managers/LGsTrayHidManager.cs) discards the task running its helper supervision loop. `Process.Start()` is outside the loop's exception handler, and the loop silently stops after more than three counted failures. Its condition counts every exit other than `-1`, even after a long uptime. The parent service can remain running after native collection has stopped.

  Retain and observe the supervision task. Apply bounded restart backoff, reset the failure window after healthy operation, and log startup/exit failures through the host. Define whether an unrecoverable collector failure leaves an explicit degraded state or terminates the service with a failure status that activates configured SCM recovery. A running parent process alone is not evidence of healthy collection. See Microsoft's [Windows service recovery guidance](https://learn.microsoft.com/en-us/dotnet/core/extensions/windows-service).

- [ ] **WS-04: Coordinate publisher readiness, shutdown, and in-flight work.**

  **Confirmed lifecycle issue; startup loss is timing-dependent.** [SharedMemoryDeviceServiceWorker.cs](../LGSBackgroundService/Worker/SharedMemoryDeviceServiceWorker.cs) subscribes in its constructor but creates the mapping only in `StartAsync`. The managers are registered before the worker, so callbacks can queue writes before the mapping exists. There is no guaranteed initial flush when the mapping becomes ready.

  On shutdown, the host stops hosted services in reverse registration order. The worker therefore disposes its mapping and semaphore before the managers stop publishing. It never disposes its subscription or awaits queued writes. Its cancellation source is not used by the write path. The native manager also returns from `StopAsync` without awaiting its helper supervision task.

  Make output ready before accepting events, publish an initial empty or current snapshot, stop event intake, await or cancel pending work, and then dispose the mapping. Await helper termination before completing service shutdown. See the [.NET host lifecycle implementation](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Microsoft.Extensions.Hosting/src/Internal/Host.cs).

- [ ] **WS-05: Publish consistent, bounded shared-memory snapshots.**

  **Confirmed code issue.** The [service writer](../LGSBackgroundService/Worker/SharedMemoryDeviceServiceWorker.cs) writes the length before the payload and advertises the full JSON length while truncating payloads beyond 4,094 bytes. Its semaphore coordinates writers only; [DeviceDataReader.cs](../LGSSharedMemoryWrapper/DeviceDataReader.cs) uses no matching synchronization. Readers can observe partial snapshots, and malformed JSON can escape from `ReadAsDevices` during deserialization.

  Introduce a reader/writer publication protocol, validate both header and capacity, and handle overflow without publishing truncated JSON. Define how readers distinguish a missing service, access denied, an empty device list, corrupt data, and stale data. A synchronized, versioned snapshot format would provide a clear compatibility contract.

- [ ] **WS-06: Define cross-account IPC permissions and use read-only reader access.**

  **Deployment-dependent access risk; unnecessary reader write access is confirmed.** The service creates `Global\LGS_Devices` using default security, executable memory access, and an inheritable handle. The reader uses the `OpenExisting(string)` and default view-accessor overloads, which request read/write access even though it only reads.

  Keep the global namespace for service-to-desktop communication. Define permissions for the service identity and intended readers, give consumers read-only access, and remove execute access and handle inheritance unless required. Validate the chosen account and ACLs rather than relying on the README's same-user requirement. Windows permits cross-account access when the object's permissions allow it; `Global\` controls namespace visibility, not authorization.

  Actual access denial was not tested. References: [Windows global namespaces](https://learn.microsoft.com/en-us/windows/win32/termserv/kernel-object-namespaces), [file-mapping security](https://learn.microsoft.com/en-us/windows/win32/memory/file-mapping-security-and-access-rights), and [.NET mapping access defaults](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.IO.MemoryMappedFiles/src/System/IO/MemoryMappedFiles/MemoryMappedFile.cs).

- [ ] **WS-07: Serialize state mutation and bound publication work.**

  **Confirmed code issue.** The [service worker](../LGSBackgroundService/Worker/SharedMemoryDeviceServiceWorker.cs) mutates a `List<LogitechDevice>` and individual records directly from message callbacks while separately serializing them on thread-pool tasks. The write semaphore does not protect those mutations. Every message schedules another task, although the shared-memory output represents only the latest state.

  Use one owned state-processing loop or consistent locking and immutable snapshots. Coalesce pending publications or use a bounded queue. Retain the processing task and release synchronization primitives in `finally`. Verify simultaneous updates from the HID and G Hub managers.

- [ ] **WS-08: Preserve service diagnostics through the host logging pipeline.**

  **Confirmed code issue.** [Program.cs](../LGSBackgroundService/Program.cs) configures Serilog with only a debug sink, and the [worker](../LGSBackgroundService/Worker/SharedMemoryDeviceServiceWorker.cs) constructs its own `SerilogLoggerProvider`. Its mapping-update errors therefore bypass the host's provider collection. Manager diagnostics also rely on `Debug.WriteLine` or console output.

  Inject host-provided loggers into the worker and managers. Configure Event Log or a durable Serilog sink with appropriate levels and retention. Record collector failures, retries, IPC failures, and state transitions. `AddWindowsService` already adds an Event Log provider when running under SCM, so the issue is not a complete absence of Event Log integration; the worker bypasses it. See [.NET Windows service integration](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Microsoft.Extensions.Hosting.WindowsServices/src/WindowsServiceLifetimeHostBuilderExtensions.cs).

- [ ] **WS-09: Recover G Hub state across boot, sign-in, and reconnects.**

  **Confirmed lifecycle gap; endpoint availability depends on deployment.** [GHubManager.cs](../LGSTrayCore/Managers/GHubManager.cs) sends subscriptions and initial enumeration once, with no reconnect subscription handler. It subscribes to `/devices/state/changed` but does not handle that path. A service can outlive G Hub startup, user sign-in, logout, and G Hub restarts.

  Restore subscriptions and request a fresh device snapshot on successful connections. Track disconnected/degraded status and use appropriate retry backoff. Test the installed G Hub behavior before login and after restart under the intended service account.

  Do not claim that G Hub being unavailable at service startup necessarily disables the manager permanently: the pinned Websocket.Client 5.5.1 `Start()` implementation handles connection failure and schedules retries with the configured `ErrorReconnectTimeout`. Session 0 alone also does not establish that a localhost TCP endpoint is unreachable. See the [pinned client implementation](https://github.com/Marfusios/websocket-client/blob/v5.5.1/src/Websocket.Client/WebsocketClient.cs).

- [ ] **WS-10: Correct native reply ownership, validation, and correlation.**

  **Confirmed code issues shared by service and standalone operation.** [HidppDevices.cs](../LGSTrayHID/HidppDevices.cs) queues reusable receive arrays, declares a single channel writer despite two read loops, and matches HID++ 2 replies without checking device index and function ID. `SetUp` indexes an empty timeout response. [HidppDevice.cs](../LGSTrayHID/HidppDevice.cs) also parses discovery replies without consistently validating their lengths.

  Queue independently owned, correctly sized messages; configure concurrency accurately; validate reply identity and length; and handle asleep/disconnected devices as expected failure cases. These defects affect the service through its child helper and remain relevant in Session 0.

- [ ] **WS-11: Own native callbacks and coordinate hotplug state.**

  **Confirmed managed-lifetime and synchronization gaps; custom native pointer lifetime remains unverified.** [HidppManagerContext.cs](../LGSTrayHID/HidppManagerContext.cs) does not retain the callback delegates or registration handles. Its device dictionaries are accessed by initialization work and removal callbacks without shared synchronization. Callback registration and device-open results are not checked.

  Retain delegates, unregister during shutdown, serialize arrival/removal processing, and validate native return values. The arrival queue copies `HidDeviceInfo` by value while retaining native pointers inside it; verify the custom hidapi callback ownership contract before assuming those pointers remain valid after callback return. The repository contains the custom DLL but not its implementation. See Microsoft's [callback lifetime requirement](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/marshalling-a-delegate-as-a-callback-method).

## Medium-priority findings

- [ ] **WS-12: Bound polling and initialization over long service uptimes.**

  **Confirmed code issue.** The `true ||` arrival guard in [HidppDevices.cs](../LGSTrayHID/HidppDevices.cs) allows repeated initialization. [HidppDevice.cs](../LGSTrayHID/HidppDevice.cs) launches polling tasks with no cancellation. [HidppManagerService.StopAsync](../LGSTrayHID/HidppManagerService.cs) does nothing, and the context queue's blocking `Take()` does not accept a cancellation token.

  Keep one initialized device per receiver slot and retain cancellable polling tasks. Give the helper its own lifetime cancellation source; the startup token is not a complete shutdown contract. Stop queue consumers, polling, reads, and native callbacks before closing handles. Verify repeated unplug/replug and suspend/resume without growing task or handle counts.

- [ ] **WS-13: Publish accurate metadata and separate liveness from battery changes.**

  **Confirmed data issue.** The [service worker](../LGSBackgroundService/Worker/SharedMemoryDeviceServiceWorker.cs) ignores `InitMessage.hasBattery`; [LogitechDevice.HasBattery](../LGSTrayPrimitives/Models/LogitechDevice.cs) consequently remains false. Existing entries also do not refresh their initialization metadata. The service never removes disconnected devices, and the IPC message model has no removal message.

  Copy battery capability metadata, update rediscovered entries, and define removal/offline behavior. Track last successful observation separately from last battery change because unchanged native readings are suppressed. Replace process-dependent fallback IDs in [HidppDevice.cs](../LGSTrayHID/HidppDevice.cs), which can cause rediscovered devices to accumulate under different IDs after helper restarts. Document voltage units: the service stores raw millivolts while the tray model converts to volts.

- [ ] **WS-14: Define service-client and standalone collector modes.**

  **Deployment-dependent coexistence risk.** Both the [service](../LGSBackgroundService/Program.cs) and [tray application](../LGSTrayUI/App.xaml.cs) start their own managers and host the fixed `LGSTray` named-pipe endpoint. The tray's local `LGSTray_DeviceList` mapping is separate from the service's `Global\LGS_Devices` mapping. The current tray entry point does not consume the service reader wrapper.

  If simultaneous service-and-tray use is intended, make the service own collection and the tray consume its data. If these are alternative deployment modes, document and enforce that choice. Scope IPC names by collector instance where simultaneous independent collectors are supported. Verify actual pipe behavior and account permissions rather than assuming coexistence works.

- [ ] **WS-15: Make the release pipeline explicit for service deployment.**

  **Confirmed configuration mismatch.** [publish.py](../publish.py) publishes only the HID and UI projects; it does not produce a service package. Its subprocess and archive-worker results are not checked. The projects target .NET 10, HID/UI publish profiles override the target to .NET 9, and [CI](../.github/workflows/nightly-builds.yml) requests .NET 8. The [service publish profile](../LGSBackgroundService/Properties/PublishProfiles/FolderProfile.pubxml) itself targets .NET 10 and is framework-dependent.

  Provide an explicit service release target, align supported SDK/framework targets, fail on publishing errors, and verify complete artifacts from clean output. For a framework-dependent service, document the required runtime. Define installation identity, recovery settings, update/rollback behavior, and configuration ownership as part of deployment documentation.

## Validation still required

These are proposed acceptance checks, not completed tests:

- Start the service from a clean published directory under the intended service identity, including from a boot before user sign-in.
- Verify settings can disable either manager and that a missing or invalid configuration produces a durable diagnostic.
- Stop and restart through SCM during active updates; verify no orphan helper, pending writer, or disposed-resource exception remains.
- Terminate or remove the helper and verify backoff, degraded-state reporting, and the configured recovery policy.
- Start G Hub late, restart it, and sign out/in while the service remains active.
- Verify allowed read-only consumers across user sessions and verify that unauthorized consumers cannot write the shared snapshot.
- Exercise concurrent reads and updates, the shared-memory capacity boundary, initial empty state, and corrupt/incomplete payload handling.
- Repeat device sleep/wake, unplug/replug, and system suspend/resume; verify stable IDs, accurate capability metadata, offline state, and bounded resource use.

The earlier forced-update condition defect remains recorded as CR-08 in the initial checklist. Its force-update entry point has no caller in the reviewed service path, so it is secondary to the active lifecycle and publication defects above.

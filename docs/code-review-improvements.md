# Code review improvements

Review date: 2026-10-18.

Scope clarification: this initial checklist combines the standalone tray application and the Windows service. Use [Windows service review](windows-service-review.md) for service-specific findings, priorities, and deployment checks. Tray controls and the HTTP server are not registered by the Windows service entry point.

Evidence: static source and configuration inspection, plus read-only MSBuild property evaluation. No build, publish, integration, or hardware tests were run. Runtime consequences below are inferred from the code unless explicitly described as verified. Every item remains open.

## High priority

- [ ] **CR-01: Produce the native helper executable and align build targets.**

  MSBuild evaluation confirmed that [LGSTrayHID.csproj](../LGSTrayHID/LGSTrayHID.csproj) has `OutputType=Library`, while [LGsTrayHidManager](../LGSTrayCore/Managers/LGsTrayHidManager.cs) launches `LGSTrayHID.exe`. Set the helper output type to an executable. Align the projects targeting .NET 10, the HID and UI publish profiles targeting .NET 9, and the [CI workflow](../.github/workflows/nightly-builds.yml) requesting .NET 8. Verify that both publish variants contain a runnable helper.

- [ ] **CR-02: Give queued HID replies independent buffers and validate their identity.**

  In [HidppDevices.cs](../LGSTrayHID/HidppDevices.cs), `ReadThread` reuses one byte array and `ProcessMessgage` queues its reference. A later read can overwrite a pending reply. Copy the received bytes before enqueueing and preserve the actual received length. Configure the channel for multiple writers because both HID read loops write to it. Match replies against device index and function ID in addition to feature index and software ID.

- [ ] **CR-03: Handle empty and incomplete HID responses before parsing.**

  `WriteRead10` returns an empty array on timeout, but `SetUp` immediately accesses `ret[2]` and `ret[3]` in [HidppDevices.cs](../LGSTrayHID/HidppDevices.cs). Feature discovery in [HidppDevice.cs](../LGSTrayHID/HidppDevice.cs) also reads parameters without validating responses. Validate message lengths and represent timeouts and protocol errors explicitly. Verify that sleeping or disconnected devices cause controlled retries instead of initialization exceptions.

- [ ] **CR-04: Retain native callback delegates and release registrations.**

  [HidppManagerContext.cs](../LGSTrayHID/HidppManagerContext.cs) passes instance-method delegates directly to `HidHotplugRegisterCallback` without retaining managed references. Store the delegates for the full native registration lifetime, retain registration handles, and unregister during shutdown. Add a hotplug check that forces garbage collection between registration and callback delivery. See Microsoft's [callback lifetime documentation](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/marshalling-a-delegate-as-a-callback-method).

- [ ] **CR-05: Make shared-memory updates complete and capacity-safe.**

  Both [SharedMemoryDeviceServiceWorker.cs](../LGSBackgroundService/Worker/SharedMemoryDeviceServiceWorker.cs) and [SharedMemoryDeviceService.cs](../LGSTrayUI/SharedMemoryDeviceService.cs) publish the length before writing the payload. Readers can observe mixed updates. Both writers also advertise the full length while truncating JSON beyond the 4,094-byte payload capacity. Coordinate readers and writers with a cross-process synchronization protocol, handle oversized payloads explicitly, and validate lengths in [DeviceDataReader.cs](../LGSSharedMemoryWrapper/DeviceDataReader.cs). Verify concurrent reads and writes and the capacity boundary.

- [ ] **CR-06: Serialize device collection mutations and expose consistent snapshots.**

  `OnInitMessage` in [LogiDeviceCollection.cs](../LGSTrayUI/LogiDeviceCollection.cs) checks for an existing device before dispatching insertion. Repeated messages can enqueue duplicates, after which `SingleOrDefault` can throw. Perform lookup and insertion together on the UI dispatcher. Give HTTP and shared-memory consumers immutable snapshots rather than the live collection. In [SharedMemoryDeviceServiceWorker.cs](../LGSBackgroundService/Worker/SharedMemoryDeviceServiceWorker.cs), coordinate list mutations with serialization; the writer semaphore currently does not protect those mutations.

## Medium priority

- [ ] **CR-07: Prevent repeated initialization and cancel device polling.**

  The `true ||` condition in [HidppDevices.cs](../LGSTrayHID/HidppDevices.cs) bypasses the existing-device guard. Repeated arrival announcements can start additional initialization and polling work. [HidppDevice.cs](../LGSTrayHID/HidppDevice.cs) starts an endless polling task without cancellation. Keep one initialized instance per receiver slot, retain its polling task, and cancel and await it on removal or shutdown.

- [ ] **CR-08: Correct the forced-update condition.**

  `UpdateBattery(true)` in [HidppDevice.cs](../LGSTrayHID/HidppDevice.cs) returns without publishing because `forceIpcUpdate` is part of the early-return condition. Suppress publication only when forcing is disabled and the battery state is unchanged. Verify changed, unchanged, and forced updates. `ForceBatteryUpdates` currently has no caller elsewhere in the repository.

- [ ] **CR-09: Restore G Hub subscriptions after reconnecting and handle device changes.**

  [GHubManager.cs](../LGSTrayCore/Managers/GHubManager.cs) sends subscriptions and initial enumeration only during startup. It subscribes to `/devices/state/changed` but does not handle that path in its parser. Repeat subscription and enumeration after reconnection, handle topology changes, and verify recovery after a G Hub restart. The Websocket.Client project documents [resubscribing after reconnection](https://github.com/Marfusios/websocket-client#reconnecting).

- [ ] **CR-10: Remove tray-icon event subscriptions during disposal.**

  [LogiDeviceIcon.xaml.cs](../LGSTrayUI/LogiDeviceIcon.xaml.cs) subscribes to device, settings, and static theme events without unsubscribing. Disposed controls remain reachable and can schedule redraws against disposed icons. Retain removable handlers, unsubscribe during disposal, and guard pending redraws. Verify repeated device selection changes followed by battery and theme updates.

## Additional improvements

- [ ] **CR-11: Serialize XML and encode HTML output.**

  Replace string replacement in [LogiDevice.GetXmlData](../LGSTrayCore/LogiDevice.cs) with structured XML serialization. HTML-encode device names and identifiers in [HttpController.cs](../LGSTrayCore/HttpServer/HttpController.cs). Verify values containing ampersands, angle brackets, and quotation marks.

- [ ] **CR-12: Default the HTTP API to loopback and scope CORS.**

  [appsettings.toml](../LGSTrayUI/appsettings.toml) binds to `0.0.0.0`, and [HttpController.cs](../LGSTrayCore/HttpServer/HttpController.cs) allows wildcard CORS. Use loopback as the default, make network exposure explicit, and restrict allowed origins according to actual consumers. Update the README to match the chosen defaults.

- [ ] **CR-13: Replace process-dependent fallback device identifiers.**

  [HidppDevice.cs](../LGSTrayHID/HidppDevice.cs) uses `DeviceName.GetHashCode()` when a serial identifier is unavailable. String hashes can change between runs and different devices with the same name receive the same fallback identifier. Prefer stable hardware-derived identity, or a deterministic digest over stable distinguishing fields. Verify that saved device selections survive helper restarts. See Microsoft's [String.GetHashCode documentation](https://learn.microsoft.com/en-us/dotnet/api/system.string.gethashcode?view=net-10.0).

- [ ] **CR-14: Stop packaging when publishing fails.**

  [publish.py](../publish.py) does not check `subprocess.run` results or ZIP worker exit codes. Fail on unsuccessful publishing or archiving, verify required artifacts before creating a release archive, and avoid packaging stale output from an earlier run.

- [ ] **CR-15: Add focused regression coverage.**

  Cover HID timeouts, queued-buffer ownership, reply matching, duplicate initialization, forced updates, shared-memory capacity and consistency, and reconnect recovery. Run automated checks in CI and keep physical-device checks separate. No test project was found in this review.

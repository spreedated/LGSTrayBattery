using LGSTrayPrimitives;
using LGSTrayPrimitives.MessageStructs;
using LGSTrayPrimitives.Models;
using MessagePipe;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static LGSTrayPrimitives.Constants;

namespace LGSBackgroundService.Worker
{
    public partial class SharedMemoryDeviceServiceWorker : IHostedService, IDisposable
    {
        private const int MAP_SIZE = 4096;
        private readonly SemaphoreSlim _updateQueue = new(1, 1);
        private MemoryMappedFile _mmf;
        private CancellationTokenSource _cts;
        private bool _disposedValue;
        private readonly ISubscriber<IpcMessage> _subscriber;
        private readonly ILogger _logger;
        private readonly List<LogitechDevice> _devices = [];

        public LogitechDevice[] Devices
        {
            get
            {
                return [.. _devices];
            }
        }

        #region Ctor
        public SharedMemoryDeviceServiceWorker(ISubscriber<IpcMessage> subscriber)
        {
            _logger = new SerilogLoggerProvider().CreateLogger("SharedMemoryDeviceService");
            _subscriber = subscriber;
            _subscriber.Subscribe(this.OnDeviceMessage);
        }
        #endregion

        private void OnDeviceMessage(IpcMessage msg)
        {
            if (msg is InitMessage init)
            {
                if (!_devices.Any(x => x.DeviceId == init.deviceId))
                {
                    _devices.Add(new() { DeviceId = init.deviceId, DeviceName = init.deviceName, DeviceType = init.deviceType });
                    this.LogDeviceDiscovered(init.deviceName);
                }
            }
            else if (msg is UpdateMessage update)
            {
                LogitechDevice d = _devices.FirstOrDefault(x => x.DeviceId == update.deviceId);

                if (d == null)
                {
                    return;
                }

                d.BatteryMileage = update.Mileage;
                d.BatteryPercentage = update.batteryPercentage;
                d.BatteryVoltage = update.batteryMVolt;
                d.PowerSupplyStatus = update.powerSupplyStatus;
                d.LastUpdate = update.updateTime;

                this.LogDeviceMessage(d.DeviceName, d.BatteryPercentage, d.PowerSupplyStatus, d.BatteryVoltage, d.BatteryMileage, d.LastUpdate);
            }

            Task.Run(() => this.RunAsync(), _cts.Token);
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _mmf = MemoryMappedFile.CreateOrOpen($"Global\\{MEMORY_MAP_NAME}", MAP_SIZE, MemoryMappedFileAccess.ReadWriteExecute, MemoryMappedFileOptions.None, System.IO.HandleInheritability.Inheritable);
            _cts = new();

            return Task.CompletedTask;
        }

        private async Task RunAsync()
        {
            await _updateQueue.WaitAsync(_cts.Token);

            try
            {
                string json = JsonSerializer.Serialize(_devices);
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);

                using var accessor = _mmf.CreateViewAccessor(0, MAP_SIZE);
                accessor.Write(0, (ushort)bytes.Length);
                accessor.WriteArray(2, bytes, 0, Math.Min(bytes.Length, MAP_SIZE - 2));
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error while updating shared memory");
            }

            _logger?.LogTrace("Shared memory updated");
            _updateQueue.Release();
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _cts?.Cancel();
            _updateQueue?.Dispose();
            _mmf?.Dispose();

            _logger?.LogTrace("SharedMemoryDeviceService stopped");

            return Task.CompletedTask;
        }

        #region Logging
        [LoggerMessage(Level = LogLevel.Trace, Message = "Device \\\"{DeviceName}\\\" updated: {BatteryPercentage:f2}%, {PowerSupplyStatus}, {BatteryVoltage}mV, {Mileage:f2}km, LastUpdate: {LastUpdate}")]
        public partial void LogDeviceMessage(string deviceName, double batteryPercentage, PowerSupplyStatus powerSupplyStatus, double batteryVoltage, double mileage, DateTimeOffset lastUpdate);

        [LoggerMessage(Level = LogLevel.Trace, Message = "New device discovered \"{DeviceName}\"")]
        public partial void LogDeviceDiscovered(string deviceName);
        #endregion

        #region Dispose
        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    _updateQueue?.Dispose();
                    _cts?.Cancel();
                    _cts?.Dispose();
                    _mmf?.Dispose();
                }

                _disposedValue = true;
            }
        }

        public void Dispose()
        {
            this.Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
        #endregion
    }
}

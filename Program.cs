using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LanAudioTest
{
    internal static class Program
    {
        private const int DefaultPort = 8787;

        public static async Task Main(string[] args)
        {
            int port = ReadIntArgument(args, "--port", DefaultPort, 1024, 65535);
            int captureBufferMs = ReadIntArgument(args, "--capture-buffer-ms", 10, 5, 100);
            int sendQueueMs = ReadIntArgument(args, "--send-queue-ms", 30, 10, 100);

            var hub = new AudioHub();
            var telemetry = new TelemetryStore();
            using var udp = new UdpRoster();
            using var sender = new AudioSender(
                hub,
                udp,
                captureBufferMs,
                sendQueueMs);

            sender.Start();

            var receiverPage = new EmbeddedFileProvider(
                typeof(Program).Assembly,
                $"{typeof(Program).Namespace}.wwwroot");

            var host = Host.CreateDefaultBuilder(args)
                .ConfigureLogging(logging => logging
                    .SetMinimumLevel(LogLevel.Warning)
                    .AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information))
                .ConfigureWebHostDefaults(web =>
                {
                    web.UseKestrel(options => options.ListenAnyIP(port));
                    web.ConfigureServices(services => services.AddSingleton(hub));
                    web.Configure(app =>
                    {
                        app.UseWebSockets(new WebSocketOptions
                        {
                            KeepAliveInterval = TimeSpan.FromSeconds(10),
                            ReceiveBufferSize = 4096
                        });

                        app.Use(async (context, next) =>
                        {
                            if (context.Request.Path == "/ws")
                            {
                                if (!context.WebSockets.IsWebSocketRequest)
                                {
                                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                    return;
                                }

                                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                                await hub.RunClientAsync(socket, context.RequestAborted);
                                return;
                            }

                            if (context.Request.Path == "/clock")
                            {
                                context.Response.ContentType = "text/plain";
                                context.Response.Headers["Cache-Control"] = "no-store";
                                await context.Response.WriteAsync(
                                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
                                return;
                            }

                            if (context.Request.Path == "/tone/start" &&
                                HttpMethods.IsPost(context.Request.Method))
                            {
                                TestTone.Start();
                                context.Response.StatusCode = StatusCodes.Status204NoContent;
                                return;
                            }

                            if (context.Request.Path == "/tone/stop" &&
                                HttpMethods.IsPost(context.Request.Method))
                            {
                                TestTone.Stop();
                                context.Response.StatusCode = StatusCodes.Status204NoContent;
                                return;
                            }

                            if (context.Request.Path == "/telemetry" &&
                                HttpMethods.IsPost(context.Request.Method))
                            {
                                if (context.Request.ContentLength > 16_384)
                                {
                                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                                    return;
                                }

                                try
                                {
                                    var report = await JsonSerializer.DeserializeAsync<TelemetryReport>(
                                        context.Request.Body,
                                        TelemetryStore.JsonOptions,
                                        context.RequestAborted);
                                    if (report == null)
                                    {
                                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                        return;
                                    }

                                    telemetry.Update(
                                        report,
                                        context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                                }
                                catch (JsonException)
                                {
                                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                }
                                return;
                            }

                            if (context.Request.Path == "/udp/subscribe" &&
                                HttpMethods.IsPost(context.Request.Method))
                            {
                                if (context.Request.ContentLength > 256)
                                {
                                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                                    return;
                                }

                                UdpSubscribeRequest? request;
                                try
                                {
                                    request = await JsonSerializer.DeserializeAsync<UdpSubscribeRequest>(
                                        context.Request.Body,
                                        TelemetryStore.JsonOptions,
                                        context.RequestAborted);
                                }
                                catch (JsonException)
                                {
                                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                    return;
                                }

                                IPAddress? address = context.Connection.RemoteIpAddress;
                                if (request == null ||
                                    request.Port < 1 ||
                                    request.Port > 65535 ||
                                    address == null)
                                {
                                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                    return;
                                }

                                if (address.IsIPv4MappedToIPv6)
                                {
                                    address = address.MapToIPv4();
                                }

                                if (!udp.Touch(address, request.Port))
                                {
                                    context.Response.StatusCode =
                                        StatusCodes.Status429TooManyRequests;
                                    return;
                                }

                                context.Response.StatusCode = StatusCodes.Status204NoContent;
                                return;
                            }

                            if (context.Request.Path == "/status")
                            {
                                context.Response.ContentType = "application/json";
                                context.Response.Headers["Cache-Control"] = "no-store";
                                await context.Response.WriteAsync(JsonSerializer.Serialize(
                                    new
                                    {
                                        clients = hub.ClientCount + udp.Count,
                                        udpClients = udp.Count,
                                        packets = sender.PacketsPublished,
                                        frames = sender.FramesPublished,
                                        captureFrames = sender.CaptureFramesReceived,
                                        captureRunning = sender.CaptureRunning,
                                        captureRestarts = sender.CaptureRestarts,
                                        captureFramesConsumed = sender.CaptureFramesConsumed,
                                        gapFilledFrames = sender.GapFilledFrames,
                                        senderUnderflows = sender.SenderUnderflows,
                                        underflowFilledFrames = sender.UnderflowFilledFrames,
                                        staleScheduleResets = sender.StaleScheduleResets,
                                        staleSchedulePackets = sender.StaleSchedulePackets,
                                        captureQueueMs = sender.CaptureQueueMs,
                                        targetCaptureQueueMs = sender.TargetCaptureQueueMs,
                                        captureDroppedFrames = sender.CaptureDroppedFrames,
                                        captureMmcssActive = AudioThreadScheduling.IsActive,
                                        packetizerLateWakeups = sender.PacketizerLateWakeups,
                                        packetizerMaxLateMs = sender.PacketizerMaxLateMs,
                                        gcGen0 = GC.CollectionCount(0),
                                        gcGen1 = GC.CollectionCount(1),
                                        gcGen2 = GC.CollectionCount(2),
                                        udpPacketsSent = udp.PacketsSent,
                                        udpSendErrors = udp.SendErrors,
                                        telemetry = telemetry.Latest
                                    },
                                    TelemetryStore.JsonOptions));
                                return;
                            }

                            if (context.Request.Path == "/telemetry/history" &&
                                HttpMethods.IsGet(context.Request.Method))
                            {
                                context.Response.ContentType = "application/json";
                                context.Response.Headers["Cache-Control"] = "no-store";
                                await context.Response.WriteAsync(
                                    JsonSerializer.Serialize(
                                        telemetry.History,
                                        TelemetryStore.JsonOptions));
                                return;
                            }

                            await next();
                        });

                        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = receiverPage });
                        app.UseStaticFiles(new StaticFileOptions { FileProvider = receiverPage });
                    });
                })
                .Build();

            ConsoleStyle style = ConsoleStyle.Output;
            Console.WriteLine();
            Console.WriteLine(style.Paint("LAN Audio Sender", Tone.Heading));
            Console.WriteLine(style.Paint("------------------------", Tone.Label));
            Console.WriteLine($"{style.Paint("Format:", Tone.Label)}    48,000 Hz stereo PCM");
            Console.WriteLine($"{style.Paint("Capture:", Tone.Label)}   {captureBufferMs} ms requested WASAPI buffer");
            Console.WriteLine($"{style.Paint("Queue:", Tone.Label)}     {sender.TargetCaptureQueueMs:0} ms send queue");
            Console.WriteLine();
            Console.WriteLine("Open one of these URLs on the MacBook:");
            foreach (IPAddress address in GetLanAddresses())
            {
                Console.WriteLine($"  {style.Paint($"http://{address}:{port}", Tone.Link)}");
            }
            Console.WriteLine();
            Console.WriteLine(style.Paint("Keep this window open. Press Ctrl+C to stop.", Tone.Label));

            try
            {
                await host.RunAsync();
            }
            finally
            {
                sender.Stop();
            }
        }

        private static int ReadIntArgument(
            IReadOnlyList<string> args,
            string name,
            int defaultValue,
            int minimum,
            int maximum)
        {
            for (int i = 0; i < args.Count - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(args[i + 1], out int parsed))
                {
                    return Math.Max(minimum, Math.Min(maximum, parsed));
                }
            }

            return defaultValue;
        }

        private static IEnumerable<IPAddress> GetLanAddresses()
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter =>
                    adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(entry => entry.Address)
                .Where(address =>
                    address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(address) &&
                    !address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                .Distinct()
                .ToArray();

            return addresses.Length == 0
                ? new[] { IPAddress.Loopback }
                : addresses;
        }
    }

    internal sealed class LowLatencyLoopbackCapture : WasapiCapture
    {
        public LowLatencyLoopbackCapture(MMDevice device, int bufferMilliseconds)
            : base(device, true, bufferMilliseconds)
        {
        }

        protected override AudioClientStreamFlags GetAudioClientStreamFlags()
        {
            return AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
        }
    }

    internal static class AudioThreadScheduling
    {
        [ThreadStatic]
        private static IntPtr mmcssHandle;

        [ThreadStatic]
        private static bool attempted;

        private static int activeRegistrations;

        public static bool IsActive => Volatile.Read(ref activeRegistrations) > 0;

        public static void EnterProAudioThread()
        {
            if (attempted)
            {
                return;
            }

            attempted = true;
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            uint taskIndex = 0;
            mmcssHandle = AvSetMmThreadCharacteristics("Pro Audio", ref taskIndex);
            if (mmcssHandle == IntPtr.Zero)
            {
                return;
            }

            AvSetMmThreadPriority(mmcssHandle, AvrtPriority.High);
            Interlocked.Increment(ref activeRegistrations);
        }

        public static void ExitProAudioThread()
        {
            if (mmcssHandle != IntPtr.Zero)
            {
                AvRevertMmThreadCharacteristics(mmcssHandle);
                mmcssHandle = IntPtr.Zero;
                Interlocked.Decrement(ref activeRegistrations);
            }
            attempted = false;
        }

        [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr AvSetMmThreadCharacteristics(
            string taskName,
            ref uint taskIndex);

        [DllImport("avrt.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AvSetMmThreadPriority(
            IntPtr avrtHandle,
            AvrtPriority priority);

        [DllImport("avrt.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

        private enum AvrtPriority
        {
            VeryLow = -2,
            Low = -1,
            Normal = 0,
            High = 1,
            Critical = 2
        }
    }

    internal sealed class TelemetryReport
    {
        public long ClientTimeUnixMs { get; set; }
        public double SafetyBufferMs { get; set; }
        public double EstimatedLatencyMs { get; set; }
        public double QueuedAudioMs { get; set; }
        public long CrackleEvents { get; set; }
        public long NetworkLosses { get; set; }
        public double BrowserOverheadMs { get; set; }
        public long PacketsReceived { get; set; }
        public double TestDurationSeconds { get; set; }
        public string Status { get; set; } = "";
        public bool TonePlaying { get; set; }
        public long ServerReceivedUnixMs { get; set; }
        public string RemoteAddress { get; set; } = "";
    }

    internal sealed class TelemetryStore
    {
        private readonly object gate = new object();
        private readonly Queue<TelemetryReport> history =
            new Queue<TelemetryReport>();
        private TelemetryReport? latest;
        private TelemetryReport? lastLogged;
        private long lastLogUnixMs;

        public static JsonSerializerOptions JsonOptions { get; } =
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };

        public TelemetryReport? Latest
        {
            get
            {
                lock (gate)
                {
                    return latest;
                }
            }
        }

        public TelemetryReport[] History
        {
            get
            {
                lock (gate)
                {
                    return history.ToArray();
                }
            }
        }

        public void Update(TelemetryReport report, string remoteAddress)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            report.ServerReceivedUnixMs = now;
            report.RemoteAddress = remoteAddress;

            bool shouldLog;
            TelemetryReport? previousLogged = null;
            lock (gate)
            {
                latest = report;
                history.Enqueue(report);
                while (history.Count > 3_600)
                {
                    history.Dequeue();
                }

                shouldLog = now - lastLogUnixMs >= 2_000;
                if (shouldLog)
                {
                    lastLogUnixMs = now;
                    previousLogged = lastLogged;
                    lastLogged = report;
                }
            }

            if (shouldLog)
            {
                Console.WriteLine(Describe(report, previousLogged));
            }
        }

        private static string Describe(TelemetryReport report, TelemetryReport? previous)
        {
            ConsoleStyle style = ConsoleStyle.Output;

            string Labeled(string value, string label)
            {
                return $"{value} {style.Paint(label, Tone.Label)}";
            }

            string ProblemCount(long count, long previousCount, string label)
            {
                string value = count.ToString(CultureInfo.CurrentCulture);
                return Labeled(count > previousCount ? style.Paint(value, Tone.Warning) : value, label);
            }

            string Setting(string name, object value)
            {
                return $"{style.Paint($"{name}=", Tone.Label)}{value}";
            }

            string[] measurements =
            {
                Labeled($"{report.EstimatedLatencyMs:F0} ms", "delay"),
                Labeled($"{report.SafetyBufferMs:F0} ms", "safety"),
                ProblemCount(report.CrackleEvents, previous?.CrackleEvents ?? 0, "crackles"),
                ProblemCount(report.NetworkLosses, previous?.NetworkLosses ?? 0, "losses"),
                Labeled($"{report.QueuedAudioMs:F1} ms", "queued"),
                Labeled($"{report.BrowserOverheadMs:F1} ms", "browser"),
                Labeled($"{report.PacketsReceived}", "packets"),
                Labeled($"{report.TestDurationSeconds:F0}s", "tested"),
                Setting("tone", report.TonePlaying),
                Setting("status", report.Status)
            };
            return $"{style.Paint($"Telemetry {report.RemoteAddress}:", Tone.Label)} {string.Join(", ", measurements)}";
        }
    }

    internal static class TimerResolution
    {
        private const uint Milliseconds = 1;

        public static void Request()
        {
            timeBeginPeriod(Milliseconds);
        }

        public static void Release()
        {
            timeEndPeriod(Milliseconds);
        }

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint milliseconds);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint milliseconds);
    }

    internal enum Tone
    {
        Good,
        Warning,
        Failure,
        Label,
        Heading,
        Link
    }

    internal sealed class ConsoleStyle
    {
        private const int StandardOutputHandle = -11;
        private const int StandardErrorHandle = -12;
        private const uint EnableVirtualTerminalProcessing = 0x0004;

        private readonly bool colorsEnabled;

        private ConsoleStyle(bool colorsEnabled)
        {
            this.colorsEnabled = colorsEnabled;
        }

        public static ConsoleStyle Output { get; } = ForHandle(StandardOutputHandle);

        public static ConsoleStyle Error { get; } = ForHandle(StandardErrorHandle);

        public string Paint(string text, Tone tone)
        {
            return colorsEnabled ? $"\u001b[{SelectGraphicRendition(tone)}m{text}\u001b[0m" : text;
        }

        private static string SelectGraphicRendition(Tone tone)
        {
            return tone switch
            {
                Tone.Good => "32",
                Tone.Warning => "33",
                Tone.Failure => "31",
                Tone.Label => "2",
                Tone.Heading => "1",
                Tone.Link => "36",
                _ => throw new ArgumentOutOfRangeException(nameof(tone), tone, null)
            };
        }

        private static ConsoleStyle ForHandle(int standardHandle)
        {
            bool noColor = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
            return new ConsoleStyle(!noColor && TryEnableVirtualTerminal(GetStdHandle(standardHandle)));
        }

        private static bool TryEnableVirtualTerminal(IntPtr handle)
        {
            return GetConsoleMode(handle, out uint mode) &&
                SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetStdHandle(int standardHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetConsoleMode(IntPtr handle, uint mode);
    }

    internal sealed class AudioSender : IDisposable
    {
        private const int SampleRate = 48000;
        private const int Channels = 2;
        private const int PacketFrames = 240; // 5 ms
        private const int PacketMilliseconds = PacketFrames * 1000 / SampleRate;
        private const int HeaderBytes = 24;
        private const uint Magic = 0x3154414C; // "LAT1" in little endian
        private const int MaximumScheduleLagMilliseconds = 80;
        private const int LateWakeupMilliseconds = 10;
        private const int FadeFrames = SampleRate * 2 / 1000;
        private const int RecoveryFrames = PacketFrames * 3; // 15 ms
        private const double QueueErrorSmoothing = 0.02;
        private const int DriftDeadbandFrames = PacketFrames;

        private readonly int captureBufferMs;
        private readonly AudioHub hub;
        private readonly UdpRoster udp;
        private readonly StereoPcmBuffer captureBuffer =
            new StereoPcmBuffer(SampleRate / 2, Channels);
        private readonly ManualResetEventSlim senderStop =
            new ManualResetEventSlim(false);
        private readonly int targetCaptureFrames;
        private volatile float endpointGain;
        private Thread? captureSupervisor;
        private volatile bool captureRunning;
        private long captureRestarts;
        private Thread? packetizerThread;
        private uint sequence;
        private long packetsPublished;
        private long framesPublished;
        private long captureFramesReceived;
        private long captureFramesConsumed;
        private long gapFilledFrames;
        private long senderUnderflows;
        private long underflowFilledFrames;
        private long staleScheduleResets;
        private long staleSchedulePackets;
        private long packetizerLateWakeups;
        private long packetizerMaxLateTicks;
        private double smoothedQueueError;
        private bool started;

        public AudioSender(
            AudioHub hub,
            UdpRoster udp,
            int captureBufferMs,
            int sendQueueMs)
        {
            this.hub = hub;
            this.udp = udp;
            this.captureBufferMs = captureBufferMs;
            targetCaptureFrames = Math.Max(
                PacketFrames * 2,
                sendQueueMs * SampleRate / 1000);
        }

        public bool CaptureRunning => captureRunning;

        public long CaptureRestarts => Interlocked.Read(ref captureRestarts);

        public long PacketsPublished => Interlocked.Read(ref packetsPublished);

        public long FramesPublished => Interlocked.Read(ref framesPublished);

        public long CaptureFramesReceived => Interlocked.Read(ref captureFramesReceived);

        public long CaptureFramesConsumed => Interlocked.Read(ref captureFramesConsumed);

        public long GapFilledFrames => Interlocked.Read(ref gapFilledFrames);

        public long SenderUnderflows => Interlocked.Read(ref senderUnderflows);

        public long UnderflowFilledFrames => Interlocked.Read(ref underflowFilledFrames);

        public long StaleScheduleResets => Interlocked.Read(ref staleScheduleResets);

        public long StaleSchedulePackets => Interlocked.Read(ref staleSchedulePackets);

        public long PacketizerLateWakeups => Interlocked.Read(ref packetizerLateWakeups);

        public double PacketizerMaxLateMs =>
            Interlocked.Read(ref packetizerMaxLateTicks) * 1000.0 / Stopwatch.Frequency;

        public double CaptureQueueMs =>
            captureBuffer.AvailableFrames * 1000.0 / SampleRate;

        public double TargetCaptureQueueMs =>
            targetCaptureFrames * 1000.0 / SampleRate;

        public long CaptureDroppedFrames => captureBuffer.DroppedFrames;

        public void Start()
        {
            if (started)
            {
                return;
            }

            senderStop.Reset();
            packetizerThread = new Thread(PacketizerLoop)
            {
                IsBackground = true,
                Name = "LAN audio packetizer",
                Priority = ThreadPriority.AboveNormal
            };
            captureSupervisor = new Thread(CaptureLoop)
            {
                IsBackground = true,
                Name = "LAN audio capture supervisor"
            };
            captureSupervisor.Start();
            packetizerThread.Start();
            started = true;
        }

        public void Stop()
        {
            if (!started)
            {
                return;
            }

            senderStop.Set();
            if (packetizerThread != null && !packetizerThread.Join(2000))
            {
                Console.Error.WriteLine(ConsoleStyle.Error.Paint("Audio packetizer did not stop within two seconds.", Tone.Failure));
            }
            packetizerThread = null;
            captureSupervisor?.Join();
            captureSupervisor = null;
            captureBuffer.Clear();
            started = false;
        }

        private void CaptureLoop()
        {
            int retryMs = 250;
            while (!senderStop.IsSet)
            {
                long framesBefore = CaptureFramesReceived;
                try
                {
                    CaptureUntilStopped();
                }
                catch (Exception error)
                {
                    if (!senderStop.IsSet)
                    {
                        Console.Error.WriteLine($"Audio capture failure (0x{error.HResult:X8}): {error}");
                    }
                }
                finally
                {
                    captureRunning = false;
                    captureBuffer.Clear();
                }

                if (senderStop.IsSet)
                {
                    return;
                }
                if (CaptureFramesReceived != framesBefore)
                {
                    retryMs = 250;
                }
                Console.Error.WriteLine(ConsoleStyle.Error.Paint($"Audio capture stopped. Reopening the default output in {retryMs} ms.", Tone.Warning));
                if (senderStop.Wait(retryMs))
                {
                    return;
                }
                Interlocked.Increment(ref captureRestarts);
                retryMs = Math.Min(retryMs * 2, 5000);
            }
        }

        private void CaptureUntilStopped()
        {
            using var devices = new MMDeviceEnumerator();
            using var output = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            using var stopped = new ManualResetEvent(false);
            using var capture = new LowLatencyLoopbackCapture(output, captureBufferMs)
            {
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels)
            };
            var volume = output.AudioEndpointVolume;
            Exception? failure = null;

            void OnVolumeNotification(AudioVolumeNotificationData data)
            {
                UpdateEndpointGain(volume, data.Muted);
                ConsoleStyle style = ConsoleStyle.Output;
                Console.WriteLine(
                    $"{style.Paint("Windows volume:", Tone.Label)} " +
                    (data.Muted ? style.Paint("muted", Tone.Warning) : $"{data.MasterVolume:P0}"));
            }

            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += (_, args) =>
            {
                AudioThreadScheduling.ExitProAudioThread();
                failure = args.Exception;
                stopped.Set();
            };
            volume.OnVolumeNotification += OnVolumeNotification;
            try
            {
                UpdateEndpointGain(volume, volume.Mute);
                string name = output.FriendlyName;
                ConsoleStyle style = ConsoleStyle.Output;
                Console.WriteLine($"{style.Paint("Capturing:", Tone.Label)} {name}");
                capture.StartRecording();
                captureRunning = true;
                // Silence is normal on idle loopback devices. Only reopen on an actual stop.
                if (WaitHandle.WaitAny(new[] { senderStop.WaitHandle, stopped }) == 0)
                {
                    capture.StopRecording();
                    stopped.WaitOne();
                    return;
                }
                if (failure != null)
                {
                    Console.Error.WriteLine(ConsoleStyle.Error.Paint($"Audio capture failure (0x{failure.HResult:X8}): {failure}", Tone.Failure));
                }
            }
            finally
            {
                volume.OnVolumeNotification -= OnVolumeNotification;
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs args)
        {
            AudioThreadScheduling.EnterProAudioThread();
            if (args.BytesRecorded <= 0)
            {
                return;
            }

            int sampleCount = args.BytesRecorded / sizeof(float);
            int frameCount = sampleCount / Channels;
            if (frameCount <= 0)
            {
                return;
            }

            Interlocked.Add(ref captureFramesReceived, frameCount);
            if (hub.ClientCount == 0 && udp.Count == 0)
            {
                return;
            }

            float[] samples = ArrayPool<float>.Shared.Rent(sampleCount);
            try
            {
                Buffer.BlockCopy(args.Buffer, 0, samples, 0, sampleCount * sizeof(float));
                captureBuffer.Write(samples, frameCount, endpointGain);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(samples);
            }
        }

        private void PacketizerLoop()
        {
            AudioThreadScheduling.EnterProAudioThread();
            TimerResolution.Request();
            var pcm = new short[PacketFrames * Channels];
            long frequency = Stopwatch.Frequency;
            long packetTicks = frequency * PacketFrames / SampleRate;
            long resetTicks = frequency * MaximumScheduleLagMilliseconds / 1000;
            long lateTicks = frequency * LateWakeupMilliseconds / 1000;
            long clockBaseTicks = Stopwatch.GetTimestamp();
            double clockBaseUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long nextPacketTicks = clockBaseTicks;
            bool primed = false;
            bool refillingAfterUnderflow = false;
            bool hadClients = false;

            try
            {
                while (!senderStop.IsSet)
                {
                    if (!WaitUntil(nextPacketTicks))
                    {
                        return;
                    }

                    long nowTicks = Stopwatch.GetTimestamp();
                    long lagTicks = nowTicks - nextPacketTicks;
                    if (lagTicks > lateTicks)
                    {
                        Interlocked.Increment(ref packetizerLateWakeups);
                        if (lagTicks > Interlocked.Read(ref packetizerMaxLateTicks))
                        {
                            Interlocked.Exchange(ref packetizerMaxLateTicks, lagTicks);
                        }
                    }

                    if (lagTicks > resetTicks)
                    {
                        long skippedPackets = Math.Min(
                            uint.MaxValue,
                            (nowTicks - nextPacketTicks) / packetTicks);
                        captureBuffer.TrimToNewest(targetCaptureFrames);
                        primed = captureBuffer.AvailableFrames >= targetCaptureFrames;
                        smoothedQueueError = 0;
                        Interlocked.Increment(ref staleScheduleResets);
                        Interlocked.Add(ref staleSchedulePackets, skippedPackets);
                        sequence = unchecked(sequence + (uint)skippedPackets);
                        nowTicks = Stopwatch.GetTimestamp();
                        nextPacketTicks = nowTicks;
                        clockBaseTicks = nowTicks;
                        clockBaseUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    }

                    bool hasClients = hub.ClientCount > 0 || udp.Count > 0;
                    if (!hasClients)
                    {
                        if (hadClients)
                        {
                            captureBuffer.Clear();
                            primed = false;
                            refillingAfterUnderflow = false;
                        }
                        hadClients = false;
                        nextPacketTicks += packetTicks;
                        continue;
                    }

                    if (!hadClients)
                    {
                        captureBuffer.Clear();
                        primed = false;
                        hadClients = true;
                    }

                    int filledFrames = 0;
                    int availableFrames = captureBuffer.AvailableFrames;
                    int refillFrames = refillingAfterUnderflow
                        ? Math.Min(targetCaptureFrames, RecoveryFrames)
                        : targetCaptureFrames;
                    if (!primed && availableFrames >= refillFrames)
                    {
                        primed = true;
                        smoothedQueueError = 0;
                    }

                    if (primed)
                    {
                        smoothedQueueError +=
                            (availableFrames - targetCaptureFrames - smoothedQueueError)
                            * QueueErrorSmoothing;
                        int driftAdjustment = Math.Abs(smoothedQueueError) < DriftDeadbandFrames
                            ? 0
                            : Math.Sign(smoothedQueueError);
                        int inputFrames = PacketFrames + driftAdjustment;

                        int consumedFrames = captureBuffer.ReadPacket(pcm, PacketFrames, inputFrames);
                        Interlocked.Add(ref captureFramesConsumed, consumedFrames);
                        if (consumedFrames < Math.Min(inputFrames, PacketFrames))
                        {
                            primed = false;
                            refillingAfterUnderflow = true;
                            Interlocked.Increment(ref senderUnderflows);
                            filledFrames = PacketFrames - consumedFrames;
                            FadePacket(pcm, consumedFrames, fadeIn: false);
                            Array.Clear(pcm, consumedFrames * Channels, filledFrames * Channels);
                        }
                        else if (refillingAfterUnderflow)
                        {
                            FadePacket(pcm, PacketFrames, fadeIn: true);
                            refillingAfterUnderflow = false;
                        }
                    }
                    else
                    {
                        Array.Clear(pcm, 0, pcm.Length);
                        filledFrames = PacketFrames;
                    }

                    double packetEndMs =
                        clockBaseUnixMs +
                        ((nextPacketTicks - clockBaseTicks) * 1000.0 / frequency);
                    PublishPacket(pcm, packetEndMs);
                    if (filledFrames > 0)
                    {
                        Interlocked.Add(ref gapFilledFrames, filledFrames);
                        if (refillingAfterUnderflow)
                        {
                            Interlocked.Add(ref underflowFilledFrames, filledFrames);
                        }
                    }

                    nextPacketTicks += packetTicks;
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(ConsoleStyle.Error.Paint($"Audio packetizer stopped: {exception.Message}", Tone.Failure));
            }
            finally
            {
                TimerResolution.Release();
                AudioThreadScheduling.ExitProAudioThread();
            }
        }

        private static void FadePacket(short[] pcm, int frames, bool fadeIn)
        {
            int length = Math.Min(FadeFrames, frames);
            int firstFrame = fadeIn ? 0 : frames - length;
            for (int frame = 0; frame < length; frame++)
            {
                int gain = fadeIn ? frame + 1 : length - frame - 1;
                int offset = (firstFrame + frame) * Channels;
                for (int channel = 0; channel < Channels; channel++)
                {
                    pcm[offset + channel] = (short)(pcm[offset + channel] * gain / length);
                }
            }
        }

        private bool WaitUntil(long targetTicks)
        {
            while (!senderStop.IsSet)
            {
                long remainingTicks = targetTicks - Stopwatch.GetTimestamp();
                if (remainingTicks <= 0)
                {
                    return true;
                }

                double remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
                if (remainingMs < 1.0)
                {
                    Thread.Yield();
                    continue;
                }

                if (senderStop.Wait((int)Math.Floor(remainingMs - 1.0)))
                {
                    return false;
                }
            }

            return false;
        }

        private void PublishPacket(short[] pcm, double packetEndMs)
        {
            int payloadBytes = PacketFrames * Channels * sizeof(short);
            byte[] packet = new byte[HeaderBytes + payloadBytes];
            uint packetSequence = unchecked(++sequence);

            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), Magic);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), packetSequence);
            BinaryPrimitives.WriteInt64LittleEndian(
                packet.AsSpan(8, 8),
                BitConverter.DoubleToInt64Bits(packetEndMs));
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16, 4), SampleRate);
            BinaryPrimitives.WriteUInt16LittleEndian(
                packet.AsSpan(20, 2),
                checked((ushort)PacketFrames));
            packet[22] = Channels;
            packet[23] = 1; // signed 16-bit little-endian PCM

            Buffer.BlockCopy(pcm, 0, packet, HeaderBytes, payloadBytes);
            hub.Publish(packet);
            udp.Publish(packet);
            Interlocked.Increment(ref packetsPublished);
            Interlocked.Add(ref framesPublished, PacketFrames);
        }

        private void UpdateEndpointGain(AudioEndpointVolume volume, bool muted)
        {
            endpointGain = muted
                ? 0.0f
                : (float)Math.Pow(10.0, volume.MasterVolumeLevel / 20.0);
        }

        public void Dispose()
        {
            Stop();
            senderStop.Dispose();
        }
    }

    internal sealed class StereoPcmBuffer
    {
        private readonly object sync = new object();
        private readonly short[] samples;
        private readonly int capacityFrames;
        private readonly int channels;
        private int readFrame;
        private int availableFrames;
        private long droppedFrames;

        public StereoPcmBuffer(int capacityFrames, int channels)
        {
            this.capacityFrames = capacityFrames;
            this.channels = channels;
            samples = new short[capacityFrames * channels];
        }

        public int AvailableFrames
        {
            get
            {
                lock (sync)
                {
                    return availableFrames;
                }
            }
        }

        public long DroppedFrames => Interlocked.Read(ref droppedFrames);

        public void Write(float[] source, int frameCount, float gain)
        {
            lock (sync)
            {
                int sourceFrame = 0;
                if (frameCount >= capacityFrames)
                {
                    int skipped = frameCount - capacityFrames;
                    sourceFrame = skipped;
                    frameCount = capacityFrames;
                    readFrame = 0;
                    availableFrames = 0;
                    Interlocked.Add(ref droppedFrames, skipped);
                }

                int overflow = availableFrames + frameCount - capacityFrames;
                if (overflow > 0)
                {
                    readFrame = (readFrame + overflow) % capacityFrames;
                    availableFrames -= overflow;
                    Interlocked.Add(ref droppedFrames, overflow);
                }

                int writeFrame = (readFrame + availableFrames) % capacityFrames;
                for (int frame = 0; frame < frameCount; frame++)
                {
                    int destinationFrame = (writeFrame + frame) % capacityFrames;
                    int sourceSample = (sourceFrame + frame) * channels;
                    int destinationSample = destinationFrame * channels;
                    for (int channel = 0; channel < channels; channel++)
                    {
                        float value = Math.Max(
                            -1.0f,
                            Math.Min(1.0f, source[sourceSample + channel] * gain));
                        samples[destinationSample + channel] = value <= -1.0f
                            ? short.MinValue
                            : (short)Math.Round(value * short.MaxValue);
                    }
                }
                availableFrames += frameCount;
            }
        }

        // Return the captured frames consumed. If capture is short, copy the
        // available frames at their natural rate and let the caller fill the tail.
        public int ReadPacket(short[] destination, int outputFrames, int inputFrames)
        {
            lock (sync)
            {
                if (availableFrames < inputFrames || inputFrames == outputFrames)
                {
                    inputFrames = Math.Min(availableFrames, outputFrames);
                    int contiguous = Math.Min(inputFrames, capacityFrames - readFrame);
                    Array.Copy(samples, readFrame * channels, destination, 0, contiguous * channels);
                    Array.Copy(samples, 0, destination, contiguous * channels,
                        (inputFrames - contiguous) * channels);
                }
                else
                {
                    double scale = (inputFrames - 1.0) / (outputFrames - 1.0);
                    for (int frame = 0; frame < outputFrames; frame++)
                    {
                        double position = frame * scale;
                        int firstOffset = (int)Math.Floor(position);
                        int secondOffset = Math.Min(inputFrames - 1, firstOffset + 1);
                        double fraction = position - firstOffset;
                        int firstFrame = (readFrame + firstOffset) % capacityFrames;
                        int secondFrame = (readFrame + secondOffset) % capacityFrames;
                        for (int channel = 0; channel < channels; channel++)
                        {
                            short first = samples[firstFrame * channels + channel];
                            short second = samples[secondFrame * channels + channel];
                            destination[frame * channels + channel] =
                                (short)Math.Round(first + ((second - first) * fraction));
                        }
                    }
                }

                readFrame = (readFrame + inputFrames) % capacityFrames;
                availableFrames -= inputFrames;
                return inputFrames;
            }
        }

        public void TrimToNewest(int frames)
        {
            lock (sync)
            {
                int dropped = Math.Max(0, availableFrames - frames);
                readFrame = (readFrame + dropped) % capacityFrames;
                availableFrames -= dropped;
                Interlocked.Add(ref droppedFrames, dropped);
            }
        }

        public void Clear()
        {
            lock (sync)
            {
                readFrame = 0;
                availableFrames = 0;
            }
        }
    }

    internal sealed class UdpSubscribeRequest
    {
        public int Port { get; set; }
    }

    internal sealed class UdpRoster : IDisposable
    {
        private const int MaxSubscribers = 8;
        private readonly ConcurrentDictionary<string, Subscriber> subscribers =
            new ConcurrentDictionary<string, Subscriber>();
        private readonly Socket socket;
        private long packetsSent;
        private long sendErrors;

        public UdpRoster()
        {
            socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
            {
                DualMode = true,
                Blocking = false
            };
        }

        public int Count => subscribers.Count;

        public long PacketsSent => Interlocked.Read(ref packetsSent);

        public long SendErrors => Interlocked.Read(ref sendErrors);

        public bool Touch(IPAddress address, int port)
        {
            var endPoint = new IPEndPoint(address, port);
            string key = endPoint.ToString();
            while (true)
            {
                if (subscribers.TryGetValue(key, out Subscriber? existing))
                {
                    existing.Touch();
                    return true;
                }

                if (subscribers.Count >= MaxSubscribers)
                {
                    return false;
                }

                if (subscribers.TryAdd(key, new Subscriber(endPoint)))
                {
                    Console.WriteLine(ConsoleStyle.Output.Paint($"UDP receiver {endPoint} ({subscribers.Count} total).", Tone.Good));
                    return true;
                }
            }
        }

        public void Publish(byte[] packet)
        {
            long now = Stopwatch.GetTimestamp();
            long ttl = Stopwatch.Frequency * 10;
            foreach (KeyValuePair<string, Subscriber> pair in subscribers)
            {
                if (now - pair.Value.LastSeenTicks > ttl)
                {
                    if (subscribers.TryRemove(pair.Key, out _))
                    {
                        Console.WriteLine(ConsoleStyle.Output.Paint(
                            $"UDP receiver timed out {pair.Value.EndPoint} ({subscribers.Count} total).",
                            Tone.Warning));
                    }
                    continue;
                }

                try
                {
                    socket.SendTo(packet, pair.Value.EndPoint);
                    Interlocked.Increment(ref packetsSent);
                }
                catch (SocketException)
                {
                    Interlocked.Increment(ref sendErrors);
                }
            }
        }

        public void Dispose()
        {
            socket.Dispose();
        }

        private sealed class Subscriber
        {
            public Subscriber(IPEndPoint endPoint)
            {
                EndPoint = endPoint;
                lastSeenTicks = Stopwatch.GetTimestamp();
            }

            public IPEndPoint EndPoint { get; }

            public long LastSeenTicks => Interlocked.Read(ref lastSeenTicks);

            private long lastSeenTicks;

            public void Touch()
            {
                Interlocked.Exchange(ref lastSeenTicks, Stopwatch.GetTimestamp());
            }
        }
    }

    internal sealed class AudioHub
    {
        private readonly ConcurrentDictionary<Guid, Client> clients =
            new ConcurrentDictionary<Guid, Client>();

        public int ClientCount => clients.Count;

        public void Publish(byte[] packet)
        {
            foreach (Client client in clients.Values)
            {
                client.Queue.Writer.TryWrite(packet);
            }
        }

        public async Task RunClientAsync(WebSocket socket, CancellationToken cancellationToken)
        {
            var client = new Client(socket);
            clients[client.Id] = client;
            Console.WriteLine(ConsoleStyle.Output.Paint($"Receiver connected ({clients.Count} total).", Tone.Good));

            try
            {
                Task sendTask = SendLoopAsync(client, cancellationToken);
                Task receiveTask = ReceiveLoopAsync(client, cancellationToken);
                await Task.WhenAny(sendTask, receiveTask);
            }
            catch (OperationCanceledException)
            {
            }
            catch (WebSocketException)
            {
            }
            finally
            {
                clients.TryRemove(client.Id, out _);
                client.Queue.Writer.TryComplete();
                if (socket.State == WebSocketState.Open ||
                    socket.State == WebSocketState.CloseReceived)
                {
                    try
                    {
                        await socket.CloseAsync(
                            WebSocketCloseStatus.NormalClosure,
                            "Receiver disconnected",
                            CancellationToken.None);
                    }
                    catch
                    {
                    }
                }

                Console.WriteLine(ConsoleStyle.Output.Paint($"Receiver disconnected ({clients.Count} total).", Tone.Warning));
            }
        }

        private static async Task SendLoopAsync(Client client, CancellationToken cancellationToken)
        {
            while (await client.Queue.Reader.WaitToReadAsync(cancellationToken))
            {
                while (client.Queue.Reader.TryRead(out byte[] packet))
                {
                    await client.Socket.SendAsync(
                        new ArraySegment<byte>(packet),
                        WebSocketMessageType.Binary,
                        true,
                        cancellationToken);
                }
            }
        }

        private static async Task ReceiveLoopAsync(Client client, CancellationToken cancellationToken)
        {
            var buffer = new byte[1024];
            while (client.Socket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result = await client.Socket.ReceiveAsync(
                    new ArraySegment<byte>(buffer),
                    cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
            }
        }

        private sealed class Client
        {
            public Client(WebSocket socket)
            {
                Socket = socket;
                Queue = Channel.CreateBounded<byte[]>(
                    new BoundedChannelOptions(40)
                    {
                        SingleReader = true,
                        SingleWriter = false,
                        FullMode = BoundedChannelFullMode.DropOldest
                    });
            }

            public Guid Id { get; } = Guid.NewGuid();
            public WebSocket Socket { get; }
            public Channel<byte[]> Queue { get; }
        }
    }

    internal static class TestTone
    {
        private static readonly object Gate = new object();
        private static CancellationTokenSource? active;

        public static void Start()
        {
            CancellationTokenSource cancellation;
            lock (Gate)
            {
                if (active != null)
                {
                    return;
                }

                cancellation = new CancellationTokenSource();
                active = cancellation;
            }

            _ = PlayAsync(cancellation);
        }

        public static void Stop()
        {
            CancellationTokenSource? cancellation;
            lock (Gate)
            {
                cancellation = active;
            }

            cancellation?.Cancel();
        }

        private static async Task PlayAsync(CancellationTokenSource cancellation)
        {
            try
            {
                using var devices = new MMDeviceEnumerator();
                using var output = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                using var player = new WasapiOut(
                    output,
                    AudioClientShareMode.Shared,
                    true,
                    20);

                var signal = new SignalGenerator(48000, 2)
                {
                    Frequency = 880,
                    Gain = 0.16,
                    Type = SignalGeneratorType.Sin
                }.Take(TimeSpan.FromMinutes(10));

                var finished = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                player.PlaybackStopped += (_, eventArgs) =>
                {
                    if (eventArgs.Exception == null)
                    {
                        finished.TrySetResult(true);
                    }
                    else
                    {
                        finished.TrySetException(eventArgs.Exception);
                    }
                };

                player.Init(signal);
                using var registration = cancellation.Token.Register(player.Stop);
                player.Play();
                await finished.Task;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(ConsoleStyle.Error.Paint($"Test tone failed: {exception.Message}", Tone.Failure));
            }
            finally
            {
                lock (Gate)
                {
                    if (ReferenceEquals(active, cancellation))
                    {
                        active = null;
                    }
                }

                cancellation.Dispose();
            }
        }
    }
}

// Captures one microphone with WASAPI (shared mode, converted by Windows to
// 48 kHz mono 16-bit) and sends 10 ms frames to the MicLink receiver over UDP.
using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MicLink
{
    internal sealed class Streamer : IDisposable
    {
        const int RATE = 48000, FRAME_SAMPLES = 480, FRAME_BYTES = FRAME_SAMPLES * 2;
        const byte T_AUDIO = 1, T_HELLO = 2, T_BYE = 3;
        const int AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = unchecked((int)0x80000000);
        const int AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
        const int AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

        readonly string deviceId;
        readonly string host;
        readonly int port;
        readonly Func<string> displayName;
        readonly Func<bool> muted;
        readonly Func<bool> denoise;
        readonly uint session;
        uint seq;
        Thread thread;
        volatile bool stopping;
        UdpClient udp;

        public volatile float Level;          // 0..1 peak of last frame (0 when muted)
        public volatile string Error;         // set if capture failed
        public volatile bool Running;
        public volatile int SendErrors;

        public string DeviceId { get { return deviceId; } }
        public string Host { get { return host; } }

        public Streamer(string deviceId, string host, int port, Func<string> displayName, Func<bool> muted, Func<bool> denoise)
        {
            this.deviceId = deviceId;
            this.host = host;
            this.port = port;
            this.displayName = displayName;
            this.muted = muted;
            this.denoise = denoise;
            this.session = (uint)new Random().Next() ^ (uint)Environment.TickCount;
        }

        public void Start()
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
            thread = new Thread(Run) { IsBackground = true, Name = "MicLink capture", Priority = ThreadPriority.AboveNormal };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        DateTime lastResolve = DateTime.MinValue, lastFail = DateTime.MinValue;
        volatile IPEndPoint target;
        volatile bool resolving;
        public volatile bool Unresolved;     // receiver name could not be found

        // Looks the name up in the background (every 30 s, or every 5 s while not
        // found) so a slow DNS answer never holds up the audio.
        bool Resolve()
        {
            var now = DateTime.UtcNow;
            bool due = target != null ? (now - lastResolve).TotalSeconds >= 30
                                      : (now - lastFail).TotalSeconds >= 5;
            if (due && !resolving)
            {
                IPAddress literal;
                if (IPAddress.TryParse(host, out literal))
                {
                    target = new IPEndPoint(literal, port);
                    lastResolve = now;
                    Unresolved = false;
                }
                else
                {
                    resolving = true;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            IPAddress ip = null;
                            foreach (var a in Dns.GetHostAddresses(host))
                                if (a.AddressFamily == AddressFamily.InterNetwork) { ip = a; break; }
                            if (ip != null)
                            {
                                target = new IPEndPoint(ip, port);
                                lastResolve = DateTime.UtcNow;
                                Unresolved = false;
                            }
                            else { lastFail = DateTime.UtcNow; Unresolved = target == null; }
                        }
                        catch { lastFail = DateTime.UtcNow; Unresolved = target == null; }
                        finally { resolving = false; }
                    });
                }
            }
            return target != null;
        }

        void Send(byte type, byte[] payload, int len)
        {
            var ep = Resolve() ? target : null;
            if (ep == null) { SendErrors++; return; }
            var pkt = new byte[16 + len];
            Encoding.ASCII.GetBytes("MLNK", 0, 4, pkt, 0);
            pkt[4] = 1; pkt[5] = type;
            pkt[6] = (byte)(denoise() ? 1 : 0);   // flags bit 0: noise suppression on receiver
            BitConverter.GetBytes(session).CopyTo(pkt, 8);
            BitConverter.GetBytes(seq++).CopyTo(pkt, 12);
            if (len > 0) Buffer.BlockCopy(payload, 0, pkt, 16, len);
            try { udp.Send(pkt, pkt.Length, ep); }
            catch { SendErrors++; target = null; }
        }

        void SendHello()
        {
            var name = Encoding.UTF8.GetBytes(displayName() ?? "Laptop");
            Send(T_HELLO, name, Math.Min(name.Length, 64));
        }

        void Run()
        {
            IMMDeviceEnumerator en = null; IMMDevice dev = null;
            IAudioClient client = null; IAudioCaptureClient capture = null;
            IntPtr fmtPtr = IntPtr.Zero;
            try
            {
                en = CoreAudio.CreateEnumerator();
                if (en.GetDevice(deviceId, out dev) != 0 || dev == null) throw new Exception("microphone not found");
                Guid iidClient = typeof(IAudioClient).GUID;
                object o;
                Marshal.ThrowExceptionForHR(dev.Activate(ref iidClient, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out o));
                client = (IAudioClient)o;


                var wfx = new WAVEFORMATEX
                {
                    wFormatTag = 1, nChannels = 1, nSamplesPerSec = RATE, wBitsPerSample = 16,
                    nBlockAlign = 2, nAvgBytesPerSec = RATE * 2, cbSize = 0
                };
                fmtPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WAVEFORMATEX)));
                Marshal.StructureToPtr(wfx, fmtPtr, false);
                Marshal.ThrowExceptionForHR(client.Initialize(0 /*shared*/,
                    AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    400000 /*40 ms buffer*/, 0, fmtPtr, IntPtr.Zero));
                Guid iidCapture = typeof(IAudioCaptureClient).GUID;
                Marshal.ThrowExceptionForHR(client.GetService(ref iidCapture, out o));
                capture = (IAudioCaptureClient)o;

                Marshal.ThrowExceptionForHR(client.Start());
                Running = true;

                var acc = new byte[FRAME_BYTES * 16];
                int accLen = 0;
                var frame = new byte[FRAME_BYTES];
                int helloTick = 0;
                SendHello();

                while (!stopping)
                {
                    Thread.Sleep(4);
                    int packet;
                    Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out packet));
                    while (packet > 0)
                    {
                        IntPtr data; int frames, flags; long p1, p2;
                        Marshal.ThrowExceptionForHR(capture.GetBuffer(out data, out frames, out flags, out p1, out p2));
                        int bytes = frames * 2;
                        if (accLen + bytes > acc.Length) accLen = 0;   // should never happen; drop
                        if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0) Array.Clear(acc, accLen, bytes);
                        else Marshal.Copy(data, acc, accLen, bytes);
                        accLen += bytes;
                        capture.ReleaseBuffer(frames);
                        Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out packet));
                    }

                    while (accLen >= FRAME_BYTES)
                    {
                        Buffer.BlockCopy(acc, 0, frame, 0, FRAME_BYTES);
                        Buffer.BlockCopy(acc, FRAME_BYTES, acc, 0, accLen - FRAME_BYTES);
                        accLen -= FRAME_BYTES;
                        if (muted())
                        {
                            Level = 0;
                        }
                        else
                        {
                            int peak = 0;
                            for (int i = 0; i < FRAME_BYTES; i += 2)
                            {
                                int s = Math.Abs((int)BitConverter.ToInt16(frame, i));
                                if (s > peak) peak = s;
                            }
                            Level = peak / 32768f;
                            Send(T_AUDIO, frame, FRAME_BYTES);
                        }
                        if (++helloTick >= 100) { helloTick = 0; SendHello(); }   // once a second
                    }
                }
                client.Stop();
            }
            catch (Exception ex)
            {
                Error = ex.Message;
            }
            finally
            {
                Running = false;
                Level = 0;
                try { Send(T_BYE, null, 0); } catch { }
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
                if (fmtPtr != IntPtr.Zero) Marshal.FreeHGlobal(fmtPtr);
            }
        }

        public bool IsAlive { get { return thread != null && thread.IsAlive; } }

        public void Dispose()
        {
            stopping = true;
            if (thread != null) thread.Join(1000);
            if (udp != null) udp.Close();
        }
    }
}

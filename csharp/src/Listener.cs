// Thread di ascolto UDP: uno per ogni porta attiva.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace ClubLogListener
{
    // Messaggio dai thread alla GUI: "log" (Level, Text), "lstatus" (Index, Text, Level), "tray" (Text)
    sealed class UiEvent
    {
        public string Kind, Level, Text;
        public int Index;

        public static UiEvent Log(string level, string text)
        {
            var e = new UiEvent();
            e.Kind = "log";
            e.Level = level;
            e.Text = text;
            return e;
        }
    }

    sealed class ListenerConfig
    {
        public string Name, Ip, Mcast;
        public int Port;
        public string ForwardHost = "";  // vuoto = nessun inoltro
        public int ForwardPort;
    }

    delegate void QsoHandler(Dictionary<string, string> rec, string program, string proto, string sender);

    sealed class Listener
    {
        sealed class Held
        {
            public double Due;
            public string Key, Proto, Ip;
            public Dictionary<string, string> Rec;
        }

        readonly int idx;
        readonly ListenerConfig cfg;
        readonly QsoHandler onQso;
        readonly Action<UiEvent> emit;
        readonly Action<string> onAlive;
        readonly Thread thread;
        volatile bool stopping;
        // Inoltro: socket verso il secondo programma e ultimo mittente, a cui tornano le sue risposte
        Socket fwd;
        IPEndPoint fwdEp;
        volatile IPEndPoint lastSender;
        bool fwdFailing;
        // QSO Logged in attesa del Logged ADIF dello stesso QSO
        List<Held> held = new List<Held>();

        public Listener(int idx, ListenerConfig cfg, QsoHandler onQso, Action<UiEvent> emit, Action<string> onAlive)
        {
            this.idx = idx;
            this.cfg = cfg;
            this.onQso = onQso;
            this.emit = emit;
            this.onAlive = onAlive ?? (name => { });
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "Listener " + cfg.Name;
        }

        public void Start() { thread.Start(); }
        public void Stop() { stopping = true; }
        public bool Join(int ms) { return thread.Join(ms); }

        void Status(string text, string level)
        {
            var e = new UiEvent();
            e.Kind = "lstatus";
            e.Index = idx;
            e.Text = text;
            e.Level = level;
            emit(e);
        }

        void Log(string level, string text)
        {
            emit(UiEvent.Log(level, "[" + cfg.Name + "] " + text));
        }

        void Run()
        {
            string ip = cfg.Ip, mcast = cfg.Mcast;
            int port = cfg.Port;
            Socket sock;
            try
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                if (mcast.Length > 0)
                    sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                sock.Bind(new IPEndPoint(IPAddress.Parse(ip), port));
                if (mcast.Length > 0)
                    sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                                         new MulticastOption(IPAddress.Parse(mcast), IPAddress.Parse(ip)));
                sock.ReceiveTimeout = 500;
            }
            catch (Exception e)
            {
                Status("ERRORE: " + e.Message, "err");
                Log("err", string.Format("impossibile ascoltare su {0}:{1}{2} - {3}", ip, port,
                    mcast.Length > 0 ? " (multicast " + mcast + ")" : "", e.Message));
                return;
            }
            string where = ip + ":" + port + (mcast.Length > 0 ? " + multicast " + mcast : "");
            Status("In ascolto su " + where + " - nessun pacchetto", "ok");
            Log("info", "in ascolto su " + where);
            if (cfg.ForwardHost.Length > 0)
                StartForward(sock);
            onAlive(cfg.Name);
            double aliveAt = Util.Now();

            var buf = new byte[65535];
            while (!stopping)
            {
                ReleaseHeld(false);
                if (Util.Now() - aliveAt >= App.AliveEveryS)
                {
                    onAlive(cfg.Name);
                    aliveAt = Util.Now();
                }
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try
                {
                    n = sock.ReceiveFrom(buf, ref remote);
                }
                catch (SocketException e)
                {
                    if (stopping)
                        break;
                    if (e.SocketErrorCode != SocketError.TimedOut)
                        Thread.Sleep(50);
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                var data = new byte[n];
                Array.Copy(buf, data, n);
                var addr = (IPEndPoint)remote;
                if (fwd != null)
                    Forward(data, addr);
                string sender = addr.Address.ToString();
                string stamp = DateTime.Now.ToString("HH:mm:ss");
                Packet p;
                try
                {
                    p = Protocols.Parse(data);
                }
                catch (Exception e)
                {
                    Status(stamp + "  pacchetto non riconosciuto da " + sender, "warn");
                    Log("warn", string.Format("pacchetto non riconosciuto da {0}:{1} ({2} byte): {3}", sender, addr.Port, n, e.Message));
                    continue;
                }
                string label = p.Proto + " " + p.Msg + (p.Info.Length > 0 ? " (" + p.Info + ")" : "");
                Status(stamp + "  ultimo: " + label + " da " + sender, "ok");
                if (p.Proto == "N1MM-XML" && p.Msg == "contactdelete")
                    Log("warn", "cancellazione QSO ricevuta: va eliminato a mano su Club Log");
                string proto = p.Proto + " " + p.Msg;
                foreach (var rec in p.Records)
                {
                    string key = sender + "|" + p.Info + "|" + Util.Get(rec, "call").ToUpperInvariant();
                    if (p.Proto == "WSJT-X" && p.Msg == "QSO Logged")
                    {
                        // WSJT-X/JTDX mandano subito dopo lo stesso QSO in ADIF, che ha l'orario UTC
                        // esplicito: se arriva si usa quello (JTDX può dare un orario sbagliato qui)
                        var h = new Held();
                        h.Due = Util.Now() + App.HoldQsoLoggedS;
                        h.Key = key;
                        h.Rec = rec;
                        h.Proto = proto;
                        h.Ip = sender;
                        held.Add(h);
                        continue;
                    }
                    if (p.Proto == "WSJT-X" && p.Msg == "Logged ADIF")
                        held.RemoveAll(h => h.Key == key);
                    onQso(rec, cfg.Name, proto, sender);
                }
            }

            ReleaseHeld(true);
            onAlive(cfg.Name);
            try
            {
                if (fwd != null)
                    fwd.Close();
                sock.Close();
            }
            catch (Exception)
            {
            }
            Status("Fermo", "info");
        }

        // Su Windows un "porta non raggiungibile" (programma di destinazione chiuso) farebbe fallire la
        // ricezione successiva sullo stesso socket: questa opzione lo ignora
        static void IgnoreConnReset(Socket s)
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            try
            {
                s.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch (Exception)
            {
            }
        }

        void StartForward(Socket sock)
        {
            string target = cfg.ForwardHost + ":" + cfg.ForwardPort;
            try
            {
                IPAddress addr;
                if (!IPAddress.TryParse(cfg.ForwardHost, out addr))
                    addr = Array.Find(Dns.GetHostAddresses(cfg.ForwardHost), a => a.AddressFamily == AddressFamily.InterNetwork);
                if (addr == null)
                    throw new Exception("nessun indirizzo IPv4 per " + cfg.ForwardHost);
                fwdEp = new IPEndPoint(addr, cfg.ForwardPort);
                fwd = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                fwd.Bind(new IPEndPoint(IPAddress.Any, 0));
                fwd.ReceiveTimeout = 500;
                IgnoreConnReset(fwd);
                IgnoreConnReset(sock);
            }
            catch (Exception e)
            {
                fwd = null;
                Log("err", "inoltro a " + target + " non attivo: " + e.Message);
                return;
            }
            Log("info", "inoltro di tutti i pacchetti a " + target);
            var t = new Thread(() => RelayReplies(sock));
            t.IsBackground = true;
            t.Name = "Inoltro " + cfg.Name;
            t.Start();
        }

        void Forward(byte[] data, IPEndPoint from)
        {
            lastSender = from;
            try
            {
                fwd.SendTo(data, fwdEp);
                if (fwdFailing)
                    Log("info", "inoltro a " + fwdEp + " ripreso");
                fwdFailing = false;
            }
            catch (Exception e)
            {
                if (!fwdFailing)  // una sola segnalazione finché il problema resta
                    Log("warn", "inoltro a " + fwdEp + " non riuscito: " + e.Message);
                fwdFailing = true;
            }
        }

        // Le risposte del secondo programma (es. comandi Reply/Highlight per WSJT-X) tornano al
        // programma che ha mandato l'ultimo pacchetto, dalla porta su cui questo lo aveva inviato
        void RelayReplies(Socket sock)
        {
            var buf = new byte[65535];
            while (!stopping)
            {
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try
                {
                    n = fwd.ReceiveFrom(buf, ref remote);
                }
                catch (SocketException)
                {
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                IPEndPoint dest = lastSender;
                if (dest == null)
                    continue;
                try
                {
                    sock.SendTo(buf, n, SocketFlags.None, dest);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception)
                {
                }
            }
        }

        void ReleaseHeld(bool force)
        {
            double now = Util.Now();
            var due = held.FindAll(h => force || h.Due <= now);
            if (due.Count == 0)
                return;
            held.RemoveAll(h => force || h.Due <= now);
            foreach (var h in due)
                onQso(h.Rec, cfg.Name, h.Proto, h.Ip);
        }
    }
}

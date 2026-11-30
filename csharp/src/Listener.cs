// Thread di ascolto UDP: uno per ogni porta attiva.

using System;
using System.Collections.Generic;
using System.Linq;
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
        // Multicast: ricezione ripresa dopo un silenzio; il secondo valore è l'ultimo pacchetto prima del silenzio
        readonly Action<string, double> onResume;
        readonly Thread thread;
        volatile bool stopping;
        // Inoltro: socket verso il secondo programma e ultimo mittente, a cui tornano le sue risposte
        Socket fwd;
        IPEndPoint fwdEp;
        volatile IPEndPoint lastSender;
        bool fwdFailing;
        // QSO Logged in attesa del Logged ADIF dello stesso QSO
        List<Held> held = new List<Held>();

        public Listener(int idx, ListenerConfig cfg, QsoHandler onQso, Action<UiEvent> emit, Action<string> onAlive,
                        Action<string, double> onResume = null)
        {
            this.idx = idx;
            this.cfg = cfg;
            this.onQso = onQso;
            this.emit = emit;
            this.onAlive = onAlive ?? (name => { });
            this.onResume = onResume ?? ((name, since) => { });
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

        Socket OpenSocket()
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                if (cfg.Mcast.Length > 0)
                    s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                s.Bind(new IPEndPoint(IPAddress.Parse(cfg.Ip), cfg.Port));
                if (cfg.Mcast.Length > 0)
                    s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                                      new MulticastOption(IPAddress.Parse(cfg.Mcast), IPAddress.Parse(cfg.Ip)));
                s.ReceiveTimeout = 500;
                if (fwd != null)
                    IgnoreConnReset(s);
                return s;
            }
            catch
            {
                s.Close();
                throw;
            }
        }

        // Multicast: se il programma viene chiuso e riaperto mentre il listener resta attivo, su Windows
        // il socket può smettere di ricevere il gruppo (succede con MSHV). Per questo il socket viene
        // rinnovato: se ne apre uno nuovo, legato alla stessa porta (ReuseAddress) e iscritto al gruppo,
        // e il vecchio resta aperto ancora McastOverlapS secondi. In quel periodo arrivano due copie di
        // ogni pacchetto e la seconda viene scartata, quindi il rinnovo non perde niente.
        // Quando, se il programma è su questo PC (se ne guardano i processi):
        //   - appena parte un suo nuovo processo: dopo McastStartTries secondi, finché non arriva un pacchetto
        //   - con heartbeat (WSJT-X, JTDX, MSHV), in esecuzione ma muto da McastSilenceS: ogni McastRetryS
        //   - senza heartbeat (DXLog, QARTest), in esecuzione: ogni McastRefreshS, l'unico modo di
        //     accorgersi di un blocco nato in un altro momento
        //   - programma chiuso o heartbeat regolari: mai
        // Se il programma è su un altro PC, o non è riconosciuto: con heartbeat ogni McastRetryS dopo il
        // Close o McastSilenceS di silenzio; senza heartbeat ogni McastRefreshS.
        // Alla ripresa dopo un'interruzione i QSO del periodo vengono cercati nel log del programma.
        volatile Socket sock;      // socket attuale (anche per le risposte dell'inoltro)
        Socket oldSock;            // socket precedente, chiuso a oldCloseAt
        double oldCloseAt;
        bool refreshFailing;
        internal static int RefreshCount;  // rinnovi riusciti, di tutte le righe (per i test)

        sealed class Recent
        {
            public Socket From;
            public string Key;
            public double At;
        }
        readonly List<Recent> recent = new List<Recent>();  // pacchetti ricevuti durante la sovrapposizione

        void RefreshSocket()
        {
            Socket s;
            try
            {
                s = OpenSocket();
            }
            catch (Exception e)
            {
                if (!refreshFailing)  // il socket attuale resta in uso: si riprova al rinnovo successivo
                    Log("warn", "rinnovo del socket multicast non riuscito: " + e.Message);
                refreshFailing = true;
                return;
            }
            Interlocked.Increment(ref RefreshCount);
            if (refreshFailing)
                Log("info", "rinnovo del socket multicast di nuovo riuscito");
            refreshFailing = false;
            CloseOld();
            oldSock = sock;
            oldCloseAt = Util.Now() + App.McastOverlapS;
            sock = s;
        }

        void CloseOld()
        {
            if (oldSock == null)
                return;
            if (oldSock != probe)  // la sonda resta aperta fino alla diagnosi
                CloseQuietly(oldSock);
            oldSock = null;
            // recent non si svuota: il socket nuovo può avere ancora in coda copie già lette dal vecchio
        }

        static void CloseQuietly(Socket s)
        {
            try
            {
                s.Close();
            }
            catch (Exception)
            {
            }
        }

        // Diagnosi: il socket in uso quando parte un nuovo processo del programma (la "sonda") resta aperto
        // finché non arriva il primo pacchetto. Un secondo dopo si scrive se quel pacchetto è arrivato
        // anche sulla sonda (il socket non si era bloccato) o solo sul socket rinnovato (blocco confermato).
        // I pacchetti della sonda vengono solo contati, non elaborati.
        Socket probe;
        int probeCount;        // pacchetti ricevuti dalla sonda dall'avvio del programma
        double probeDecideAt;  // 0 = primo pacchetto non ancora arrivato

        void StartProbe()
        {
            EndProbe();
            probe = sock;
            probeCount = 0;
            probeDecideAt = 0;
        }

        void EndProbe()
        {
            if (probe != null && probe != sock && probe != oldSock)
                CloseQuietly(probe);
            probe = null;
        }

        void ReportProbe()
        {
            string prog = cfg.Name;
            if (probe == sock)
                Log("info", string.Format("diagnosi: il primo pacchetto dopo l'avvio di {0} è arrivato prima di qualunque " +
                                          "rinnovo, sul socket aperto prima dell'avvio: nessun blocco", prog));
            else if (probeCount > 0)
                Log("info", string.Format("diagnosi: il primo pacchetto dopo l'avvio di {0} è arrivato anche sul socket aperto " +
                                          "prima dell'avvio: nessun blocco, questa volta il rinnovo non era necessario", prog));
            else
                Log("warn", string.Format("diagnosi: il primo pacchetto dopo l'avvio di {0} è arrivato solo sul socket rinnovato: " +
                                          "quello aperto prima dell'avvio non riceveva più (blocco confermato, risolto dal rinnovo)", prog));
            EndProbe();
        }

        // Durante la sovrapposizione lo stesso pacchetto multicast arriva su entrambi i socket: la copia
        // arrivata sull'altro socket si scarta (anche dall'inoltro, che non deve mandarlo due volte)
        bool IsOverlapCopy(Socket from, byte[] data, IPEndPoint addr)
        {
            if (oldSock == null && recent.Count == 0)
                return false;
            double now = Util.Now();
            recent.RemoveAll(r => now - r.At > App.McastOverlapS + 1);
            string key = addr + "|" + Convert.ToBase64String(data);
            int i = recent.FindIndex(r => r.Key == key && r.From != from);
            if (i >= 0)
            {
                recent.RemoveAt(i);
                return true;
            }
            if (oldSock == null)
                return false;  // sovrapposizione finita: si controllano solo le copie ancora in coda
            var rc = new Recent();
            rc.From = from;
            rc.Key = key;
            rc.At = now;
            recent.Add(rc);
            return false;
        }

        // Stato del ciclo di ricezione
        double aliveAt, lastPacket, lastRefresh, procAt;
        bool silent;     // ricezione interrotta (programma chiuso o muto): alla ripresa si guarda nel log
        bool retrying;   // rinnovo ogni McastRetryS finché non arriva un pacchetto
        bool beats;      // il programma manda l'heartbeat: il silenzio vuol dire che qualcosa non va
        Func<string, bool> procMatch;      // riconosce i processi del programma; null = non riconosciuto
        HashSet<int> pids = new HashSet<int>();     // processi del programma in esecuzione, esclusi quelli in chiusura
        HashSet<int> allPids = new HashSet<int>();  // tutti i processi del programma all'ultimo controllo
        // Processi che hanno mandato il Close, con il momento del Close: MSHV può restare in vita parecchi
        // secondi dopo, e intanto non va considerato in esecuzione
        readonly Dictionary<int, double> closing = new Dictionary<int, double>();
        bool remote;                        // pacchetti da un altro PC: i processi di questo PC non contano
        readonly List<double> startTries = new List<double>();  // rinnovi previsti dopo l'avvio del programma

        bool Local { get { return procMatch != null && !remote; } }

        void CheckProcesses(double now)
        {
            var current = Processi.Pids(procMatch);
            var started = current.Where(id => !allPids.Contains(id)).OrderBy(id => id).ToList();
            var ended = allPids.Where(id => !current.Contains(id)).OrderBy(id => id).ToList();
            allPids = current;
            var effective = new HashSet<int>(current.Where(id => !closing.ContainsKey(id)));
            bool closed = pids.Count > 0 && effective.Count == 0;
            pids = effective;
            if (!Local)
            {
                foreach (int id in ended)
                    closing.Remove(id);
                return;
            }
            foreach (int id in ended)
            {
                double at;
                if (closing.TryGetValue(id, out at))
                {
                    closing.Remove(id);
                    Log("info", string.Format("processo {0} di {1} terminato {2:F0} s dopo il messaggio di chiusura", id, cfg.Name, now - at));
                }
                else if (effective.Count > 0)
                    Log("info", string.Format("processo {0} di {1} terminato; ancora in esecuzione: {2}", id, cfg.Name,
                                              string.Join(", ", effective.OrderBy(x => x))));
                else if (!closed)
                    Log("info", string.Format("processo {0} di {1} terminato", id, cfg.Name));
            }
            if (started.Count > 0)
            {
                // Nuovo processo: è il momento in cui il socket può smettere di ricevere
                startTries.Clear();
                foreach (int s in App.McastStartTries)
                    startTries.Add(now + s);
                retrying = false;
                silent = true;
                StartProbe();
                Log("info", string.Format("{0} avviato (processo {1}): rinnovo il socket multicast nei prossimi {2} s finché " +
                    "non arrivano pacchetti", cfg.Name, string.Join(", ", started), App.McastStartTries[App.McastStartTries.Length - 1]));
            }
            else if (closed)
            {
                Log("info", string.Format("{0} chiuso (processo {1}, senza messaggio di chiusura): il socket multicast verrà " +
                                          "rinnovato al suo riavvio", cfg.Name, string.Join(", ", ended)));
                EndProbe();
                startTries.Clear();
                retrying = false;
                silent = true;
            }
        }

        void CheckMulticast(double now)
        {
            if (oldSock != null && now >= oldCloseAt)
                CloseOld();
            if (probe != null && probeDecideAt > 0 && now >= probeDecideAt)
                ReportProbe();
            if (procMatch != null && now - procAt >= 2)
            {
                procAt = now;
                CheckProcesses(now);
            }
            bool running = !Local || pids.Count > 0;  // su un altro PC si suppone in esecuzione
            if (Local && !running)
                retrying = false;
            if (beats && running && !retrying && startTries.Count == 0 && now - lastPacket >= App.McastSilenceS)
            {
                retrying = true;
                silent = true;
                lastRefresh = 0;  // rinnovo subito
                Log("info", string.Format("nessun pacchetto da {0} s{1}: rinnovo il socket multicast ogni {2} s " +
                    "finché la ricezione non riprende", App.McastSilenceS, Local ? " con " + cfg.Name + " in esecuzione" : "",
                    App.McastRetryS));
            }
            bool refresh = false;
            if (startTries.Count > 0 && now >= startTries[0])
            {
                startTries.RemoveAt(0);
                refresh = true;
            }
            if (retrying && now - lastRefresh >= App.McastRetryS)
                refresh = true;
            if (!beats && running && now - lastRefresh >= App.McastRefreshS)
                refresh = true;
            if (refresh)
            {
                RefreshSocket();
                lastRefresh = now;
            }
        }

        void Run()
        {
            string ip = cfg.Ip, mcast = cfg.Mcast;
            int port = cfg.Port;
            try
            {
                sock = OpenSocket();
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
                StartForward();
            onAlive(cfg.Name);
            aliveAt = lastPacket = lastRefresh = Util.Now();  // lastPacket all'inizio: avvio dell'ascolto
            beats = LogProgrammi.Programs.Contains(cfg.Name);
            if (mcast.Length > 0)
            {
                procMatch = Processi.Matcher(cfg.Name);
                if (procMatch != null)
                {
                    pids = Processi.Pids(procMatch);  // già in esecuzione: il socket è appena stato aperto
                    allPids = new HashSet<int>(pids);
                    if (pids.Count > 0)
                        Log("info", string.Format("{0} già in esecuzione (processo {1})", cfg.Name,
                                                  string.Join(", ", pids.OrderBy(x => x))));
                }
                procAt = Util.Now();
            }

            var buf = new byte[65535];
            while (!stopping)
            {
                ReleaseHeld(false);
                double now = Util.Now();
                // Durante il silenzio multicast non si aggiorna l'ultimo momento in ascolto: se il listener
                // viene chiuso prima della ripresa, al prossimo avvio il recupero dai log copre anche il silenzio
                if (now - aliveAt >= App.AliveEveryS)
                {
                    if (!silent)
                        onAlive(cfg.Name);
                    aliveAt = now;
                }
                if (mcast.Length > 0)
                    CheckMulticast(now);

                var ready = new List<Socket> { sock };
                if (oldSock != null)
                    ready.Add(oldSock);
                if (probe != null && probe != sock && probe != oldSock)
                    ready.Add(probe);
                try
                {
                    Socket.Select(ready, null, null, 500000);  // al massimo mezzo secondo
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (stopping)
                        break;
                    Thread.Sleep(50);
                    continue;
                }
                foreach (var s in ready)
                {
                    EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    int n;
                    try
                    {
                        n = s.ReceiveFrom(buf, ref remote);
                    }
                    catch (SocketException)
                    {
                        continue;
                    }
                    catch (ObjectDisposedException)
                    {
                        continue;
                    }
                    if (s == probe)
                    {
                        probeCount++;
                        if (s != sock && s != oldSock)
                            continue;  // la sonda serve solo alla diagnosi
                    }
                    var data = new byte[n];
                    Array.Copy(buf, data, n);
                    var addr = (IPEndPoint)remote;
                    if (IsOverlapCopy(s, data, addr))
                        continue;
                    Process(data, addr);
                }
            }

            ReleaseHeld(true);
            if (!silent)
                onAlive(cfg.Name);
            CloseOld();
            EndProbe();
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

        void Process(byte[] data, IPEndPoint addr)
        {
            if (silent)
            {
                Log("info", "pacchetti di nuovo in arrivo" + (LogProgrammi.Programs.Contains(cfg.Name)
                    ? ": cerco nel log del programma i QSO del periodo di silenzio" : ""));
                onResume(cfg.Name, lastPacket);
                onAlive(cfg.Name);
                aliveAt = Util.Now();
                lastRefresh = Util.Now();  // il socket attuale funziona: prossimo rinnovo tra McastRefreshS
            }
            if (probe != null && probeDecideAt == 0)
                probeDecideAt = Util.Now() + 1;  // si aspetta un secondo l'eventuale copia sulla sonda
            silent = false;
            retrying = false;
            startTries.Clear();  // il socket riceve: i rinnovi dopo l'avvio non servono più
            lastPacket = Util.Now();
            if (procMatch != null && !remote && !Processi.IsLocal(addr.Address))
            {
                remote = true;
                Log("info", string.Format("pacchetti da un altro PC ({0}): i rinnovi del socket multicast non dipendono " +
                                          "più dai processi di questo PC", addr.Address));
            }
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
                Log("warn", string.Format("pacchetto non riconosciuto da {0}:{1} ({2} byte): {3}", sender, addr.Port, data.Length, e.Message));
                return;
            }
            string label = p.Proto + " " + p.Msg + (p.Info.Length > 0 ? " (" + p.Info + ")" : "");
            Status(stamp + "  ultimo: " + label + " da " + sender, "ok");
            if (p.Proto == "WSJT-X")
                beats = true;
            if (p.Proto == "N1MM-XML" && p.Msg == "contactdelete")
                Log("warn", "cancellazione QSO ricevuta: va eliminato a mano su Club Log");
            if (cfg.Mcast.Length > 0 && p.Proto == "WSJT-X" && p.Msg == "Close")
            {
                // Il programma si chiude: se viene riaperto subito il socket potrebbe non ricevere più.
                // Su questo PC si aspetta il nuovo processo; altrimenti si rinnova ogni McastRetryS secondi
                // finché il programma non torna a trasmettere
                silent = true;
                if (Local)
                {
                    // Il processo può restare in vita ancora a lungo: da ora non conta più come in esecuzione
                    double now = Util.Now();
                    foreach (int id in pids)
                        closing[id] = now;
                    Log("info", string.Format("il programma si è chiuso{0}: il socket multicast verrà rinnovato al suo riavvio",
                        pids.Count > 0 ? " (processo " + string.Join(", ", pids.OrderBy(x => x)) + ")" : ""));
                    pids = new HashSet<int>();
                    EndProbe();
                    startTries.Clear();
                    retrying = false;
                }
                else
                {
                    Log("info", string.Format("il programma si è chiuso: rinnovo il socket multicast ogni {0} s " +
                                              "finché non torna a trasmettere", App.McastRetryS));
                    retrying = true;
                    lastRefresh = 0;
                }
            }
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

        void StartForward()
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
            var t = new Thread(RelayReplies);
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
        void RelayReplies()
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
                    sock.SendTo(buf, n, SocketFlags.None, dest);  // sock può essere stato riaperto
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

// Programmi in esecuzione su questo PC, per sapere quando un programma che manda in multicast viene
// avviato (il momento in cui il socket del listener può smettere di ricevere) o chiuso.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ClubLogListener
{
    static class Processi
    {
        static readonly object sync = new object();
        static double readAt = -1;
        static List<KeyValuePair<int, string>> list = new List<KeyValuePair<int, string>>();
        static HashSet<IPAddress> localIps;

        // Nome del processo (senza .exe e senza cartella, quindi indipendente dall'installazione)
        // per ogni riga; null = programma non riconosciuto, si va senza processi
        public static Func<string, bool> Matcher(string program)
        {
            switch (program)
            {
                case "WSJT-X": return n => n == "wsjtx";
                case "JTDX": return n => n == "jtdx";
                case "MSHV": return n => n.StartsWith("mshv");   // MSHV_WIN64, nome che cambia con la versione
                case "DXLog": return n => n == "dxlog.net" || n == "dxlog";
                case "QARTest": return n => n == "qartest";
            }
            return null;
        }

        // Numeri dei processi del programma in esecuzione; l'elenco di Windows si legge al massimo ogni
        // secondo e mezzo, anche se lo chiedono più righe
        public static HashSet<int> Pids(Func<string, bool> match)
        {
            lock (sync)
            {
                if (Util.Now() - readAt >= 1.5)
                {
                    var fresh = new List<KeyValuePair<int, string>>();
                    foreach (var p in System.Diagnostics.Process.GetProcesses())
                    {
                        try
                        {
                            fresh.Add(new KeyValuePair<int, string>(p.Id, p.ProcessName.ToLowerInvariant()));
                        }
                        catch (Exception)
                        {
                        }
                        finally
                        {
                            p.Dispose();
                        }
                    }
                    list = fresh;
                    readAt = Util.Now();
                }
                return new HashSet<int>(list.Where(kv => match(kv.Value)).Select(kv => kv.Key));
            }
        }

        // Il pacchetto viene da questo PC? (loopback o uno dei suoi indirizzi IPv4)
        public static bool IsLocal(IPAddress addr)
        {
            if (IPAddress.IsLoopback(addr))
                return true;
            lock (sync)
            {
                if (localIps == null || !localIps.Contains(addr))
                    localIps = ReadLocalIps();  // gli indirizzi possono cambiare (DHCP, VPN)
                return localIps.Contains(addr);
            }
        }

        static HashSet<IPAddress> ReadLocalIps()
        {
            var ips = new HashSet<IPAddress>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                            ips.Add(ua.Address);
            }
            catch (Exception)
            {
            }
            return ips;
        }
    }
}

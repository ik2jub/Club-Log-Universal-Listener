"""Simula in audio tre QSO FT8 completi, per provare MSHV (o WSJT-X/JTDX) e il listener senza radio.

I segnali sono generati con ft8sim di WSJT-X (stessa codifica dei programmi veri) e suonati su un
cavo audio virtuale, sincronizzati con l'orologio UTC come segnali veri ricevuti dalla radio.

Sequenza (MSHV trasmette nei periodi pari, :00 e :30; le stazioni rispondono nei dispari):
    MSHV:   CQ IK2JUB JN45
    K1ABC:  IK2JUB K1ABC FN42        MSHV: K1ABC IK2JUB -12
    K1ABC:  IK2JUB K1ABC R-11        MSHV: K1ABC IK2JUB RR73   (QSO registrato)
    K1ABC:  IK2JUB K1ABC 73    +  IK4XYZ:  IK2JUB IK4XYZ JN54   (chiamata della stazione successiva)
    ... e così via per IK4XYZ e DL1ABC.

Preparazione:
  - MSHV: ingresso audio "CABLE Output (VB-Audio Virtual Cable)", uscita audio su un altro
    dispositivo (non CABLE Input, altrimenti MSHV sente la propria trasmissione); modo FT8; il proprio
    nominativo uguale a --mycall; trasmissione nel periodo pari (1st); sequenza automatica attiva.
  - Senza radio collegata MSHV "trasmette" solo l'audio: va bene così.

Uso:
    python simula_ft8.py --verifica           controlla con jt9 che i segnali si decodifichino
    python simula_ft8.py                      sequenza automatica, un messaggio per periodo
    python simula_ft8.py --manuale            ogni stazione ripete finché non premi Invio
    python simula_ft8.py --stazioni K1ABC:FN42,DL1ABC:JO62

Avviato lo script, fai partire il CQ in MSHV e premi Invio mentre lo trasmette: la prima risposta
arriva nel periodo successivo. Quando arriva una chiamata, fai doppio clic su di essa in MSHV.
"""
import argparse
import datetime as dt
import os
import random
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import wave

import numpy as np

WSJTX_BIN = r"C:\WSJT\wsjtx\bin"
FS_FT8 = 12000          # frequenza di campionamento di ft8sim e jt9
FS_OUT = 48000          # frequenza di uscita verso la scheda audio
SLOT = 15.0             # durata di un periodo FT8 (s)
NOISE = 0.1             # deviazione standard del rumore di fondo (scala -1..1)

# Stazioni di default: nominativo, locatore, frequenza audio (Hz), SNR con cui le si riceve (dB)
DEFAULT_STATIONS = [("K1ABC", "FN42", 1240, -12), ("IK4XYZ", "JN54", 1650, -6), ("DL1ABC", "JO62", 870, -15)]


def ft8sim(message, freq, workdir):
    """Segnale FT8 pulito (senza rumore) di 15 s a 12 kHz, ampiezza di picco 1."""
    exe = os.path.join(WSJTX_BIN, "ft8sim.exe")
    d = tempfile.mkdtemp(dir=workdir)
    r = subprocess.run([exe, message, str(freq), "0.0", "0", "0", "1", "99"], cwd=d,
                       capture_output=True, text=True)
    files = [f for f in os.listdir(d) if f.endswith(".wav")]
    if r.returncode != 0 or not files:
        sys.exit("ft8sim non ha generato il messaggio %r:\n%s%s" % (message, r.stdout, r.stderr))
    with wave.open(os.path.join(d, files[0])) as w:
        a = np.frombuffer(w.readframes(w.getnframes()), dtype=np.int16).astype(np.float32) / 32767.0
    return a


def amplitude(snr_db):
    """Ampiezza della sinusoide che dà quell'SNR nei 2500 Hz di riferimento di WSJT-X."""
    noise_2500 = NOISE ** 2 * 2500.0 / (FS_FT8 / 2.0)
    return float(np.sqrt(2.0 * noise_2500 * 10 ** (snr_db / 10.0)))


def build_steps(mycall, stations):
    """Lista dei periodi di ricezione: ogni elemento è la lista di (messaggio, freq, snr)."""
    steps = []
    for i, (call, grid, freq, snr) in enumerate(stations):
        rpt = "R%+03d" % max(-24, min(-1, snr + random.randint(-3, 3)))
        call_msg = (mycall + " " + call + " " + grid, freq, snr)
        if i == 0:
            steps.append([call_msg])
        else:
            steps[-1].append(call_msg)  # chiama insieme al 73 della stazione precedente
        steps.append([(mycall + " " + call + " " + rpt, freq, snr)])
        steps.append([(mycall + " " + call + " 73", freq, snr)])
    return steps


def mix(step, signals, fs, with_noise):
    """15 s di audio con i messaggi del periodo (ognuno spostato di un piccolo DT casuale)."""
    n = int(SLOT * fs)
    out = np.random.normal(0.0, NOISE, n).astype(np.float32) if with_noise else np.zeros(n, np.float32)
    for msg, freq, snr in step:
        sig = signals[(msg, freq)]
        if fs != FS_FT8:
            t_out = np.arange(int(len(sig) * fs / FS_FT8)) / fs
            sig = np.interp(t_out, np.arange(len(sig)) / FS_FT8, sig).astype(np.float32)
        shift = int(random.uniform(0.0, 0.3) * fs)
        seg = sig[:n - shift] * amplitude(snr)
        out[shift:shift + len(seg)] += seg
    return out


def verify(steps, signals, workdir):
    """Decodifica ogni periodo con jt9 e controlla che ci siano tutti i messaggi."""
    jt9 = os.path.join(WSJTX_BIN, "jt9.exe")
    ok = True
    for k, step in enumerate(steps, 1):
        a = mix(step, signals, FS_FT8, True)
        d = tempfile.mkdtemp(dir=workdir)
        path = os.path.join(d, "periodo_%02d.wav" % k)
        with wave.open(path, "wb") as w:
            w.setnchannels(1)
            w.setsampwidth(2)
            w.setframerate(FS_FT8)
            w.writeframes((np.clip(a, -1, 1) * 32767).astype(np.int16).tobytes())
        r = subprocess.run([jt9, "-8", path], cwd=d, capture_output=True, text=True)
        decoded = [l for l in r.stdout.splitlines() if "~" in l]
        for msg, freq, snr in step:
            line = next((l for l in decoded if l.split("~", 1)[1].strip() == msg), None)
            if line:
                print("  periodo %d: OK      %-26s %s" % (k, msg, " ".join(line.split()[1:4])))
            else:
                ok = False
                print("  periodo %d: MANCA   %s" % (k, msg))
    return ok


class Player:
    """Flusso audio continuo: rumore di fondo e, nei periodi programmati, i messaggi."""

    def __init__(self, device):
        import sounddevice as sd
        self.sd = sd
        self.slots = {}          # numero assoluto del periodo -> audio a FS_OUT
        self.frames = 0
        self.lock = threading.Lock()
        self.stream = sd.OutputStream(device=device, samplerate=FS_OUT, channels=1, dtype="float32",
                                      latency="low", callback=self.callback)

    def start(self):
        self.stream.start()
        # Ora UTC del primo campione: momento dell'avvio più la latenza dell'uscita
        self.t0 = time.time() + self.stream.latency

    def callback(self, outdata, frames, time_info, status):
        t = self.t0 + (self.frames + np.arange(frames)) / FS_OUT
        self.frames += frames
        out = np.random.normal(0.0, NOISE, frames).astype(np.float32)
        slot = np.floor(t / SLOT).astype(np.int64)
        with self.lock:
            for s in np.unique(slot):
                buf = self.slots.get(int(s))
                if buf is None:
                    continue
                idx = np.nonzero(slot == s)[0]
                pos = ((t[idx] - s * SLOT) * FS_OUT).astype(np.int64)
                valid = pos < len(buf)
                out[idx[valid]] += buf[pos[valid]]
        outdata[:, 0] = np.clip(out, -1.0, 1.0)

    def schedule(self, slot, audio):
        with self.lock:
            self.slots[slot] = audio
            for old in [s for s in self.slots if s < slot - 4]:
                del self.slots[old]


def find_device(name):
    import sounddevice as sd
    devs = sd.query_devices()
    apis = sd.query_hostapis()
    matches = [i for i, d in enumerate(devs) if d["max_output_channels"] > 0 and name.lower() in d["name"].lower()]
    if not matches:
        sys.exit("Uscita audio %r non trovata. Uscite disponibili:\n%s" % (name, "\n".join(
            "  " + d["name"] for d in devs if d["max_output_channels"] > 0)))
    # MME accetta qualunque frequenza di campionamento: si preferisce quella
    matches.sort(key=lambda i: apis[devs[i]["hostapi"]]["name"] != "MME")
    return matches[0], devs[matches[0]]["name"]


def utc(t):
    return dt.datetime.fromtimestamp(t, dt.timezone.utc).strftime("%H:%M:%S")


def enter_pressed():
    import msvcrt
    hit = False
    while msvcrt.kbhit():
        if msvcrt.getwch() in "\r\n":
            hit = True
    return hit


def wait_until(t):
    while True:
        left = t - time.time()
        if left <= 0:
            return
        time.sleep(min(left, 0.2))


def run(steps, signals, args):
    dev, devname = find_device(args.dispositivo)
    audio = [mix(step, signals, FS_OUT, False) for step in steps]
    player = Player(dev)
    player.start()
    rx_parity = 1 if args.tx_mshv == "pari" else 0
    print("Uscita audio: %s (rumore di fondo attivo)" % devname)
    print("MSHV trasmette nei periodi %s, le stazioni rispondono nei %s." % (
        args.tx_mshv, "dispari" if rx_parity else "pari"))
    input("Fai partire il CQ in MSHV e premi Invio mentre lo trasmette... ")
    now = time.time()
    slot = int(now // SLOT) + 1
    while slot % 2 != rx_parity:
        slot += 1
    k = 0
    while k < len(steps):
        player.schedule(slot, audio[k])
        start = slot * SLOT
        msgs = "  +  ".join(m for m, f, s in steps[k])
        print("%s  le stazioni trasmettono: %s" % (utc(start), msgs))
        wait_until(start + SLOT - 1.0)
        if not args.manuale:
            k += 1
        else:
            print("         Invio = passa al messaggio successivo, altrimenti la stazione ripete", end="\r")
            wait_until(start + 2 * SLOT - 1.0)  # il periodo di trasmissione di MSHV
            print(" " * 80, end="\r")
            if enter_pressed():
                k += 1
        slot += 2
    wait_until((slot - 1) * SLOT + 0.5)
    print("Sequenza finita: i QSO dovrebbero essere nel log di MSHV e arrivati al listener.")
    player.stream.stop()


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--mycall", default="IK2JUB", help="nominativo impostato in MSHV (default: IK2JUB)")
    ap.add_argument("--stazioni", help="stazioni che rispondono, CALL:LOCATORE separati da virgole")
    ap.add_argument("--dispositivo", default="CABLE Input", help="uscita audio (default: CABLE Input)")
    ap.add_argument("--tx-mshv", choices=("pari", "dispari"), default="pari",
                    help="periodo in cui trasmette MSHV (default: pari, :00 e :30)")
    ap.add_argument("--manuale", action="store_true", help="ogni messaggio si ripete finché non premi Invio")
    ap.add_argument("--verifica", action="store_true", help="controlla con jt9 la decodifica, senza audio")
    args = ap.parse_args()

    stations = DEFAULT_STATIONS
    if args.stazioni:
        stations = []
        for i, item in enumerate(args.stazioni.split(",")):
            call, _, grid = item.strip().upper().partition(":")
            base = DEFAULT_STATIONS[i % len(DEFAULT_STATIONS)]
            stations.append((call, grid or base[1], base[2] + 40 * (i // 3), base[3]))
    mycall = args.mycall.strip().upper()
    steps = build_steps(mycall, stations)

    if not os.path.exists(os.path.join(WSJTX_BIN, "ft8sim.exe")):
        sys.exit("ft8sim.exe non trovato in " + WSJTX_BIN + ": serve WSJT-X installato.")
    workdir = tempfile.mkdtemp(prefix="simula_ft8_")
    try:
        print("Generazione dei segnali con ft8sim...")
        signals = {}
        for step in steps:
            for msg, freq, snr in step:
                signals[(msg, freq)] = ft8sim(msg, freq, workdir)
        if args.verifica:
            print("Decodifica di prova con jt9:")
            sys.exit(0 if verify(steps, signals, workdir) else 1)
        run(steps, signals, args)
    except KeyboardInterrupt:
        print("\nInterrotto.")
    finally:
        shutil.rmtree(workdir, ignore_errors=True)


if __name__ == "__main__":
    main()

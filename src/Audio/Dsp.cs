using System;
using System.Collections.Generic;
using System.Linq;

namespace GuitarProGamer
{
    /// <summary>Detect plucks on the sample clock, independently of the rendering frame rate.</summary>
    internal sealed class AttackDetector
    {
        public const double BlockSeconds = .005;
        const int Window = 3, History = 16;
        readonly (double energy, double edge)[] _blocks = new (double, double)[History];
        double _previous;
        int _cooldown;

        public void Reset()
        {
            Array.Clear(_blocks);
            _previous = 0;
            _cooldown = 0;
        }

        // Compare 15 ms windows rather than individual peaks of a low string.
        // A pick can also add a sharp transient without making the note louder.
        public bool Push(ReadOnlySpan<float> block, double gate)
        {
            double energy = 0, edge = 0, spike = 0;
            foreach (double x in block)
            {
                double d = x - _previous;
                energy += x * x;
                edge += d * d;
                spike = Math.Max(spike, d * d);
                _previous = x;
            }
            Array.Copy(_blocks, 0, _blocks, 1, History - 1);
            _blocks[0] = (energy, edge - spike); // Ignore an isolated discontinuity.
            if (_cooldown > 0) { _cooldown--; return false; }
            var (power, brightness) = SumWindow(0);
            double floor = gate * gate * block.Length * Window;
            if (power < floor) return false;

            // Compare against the strongest recent window so beating, vibrato
            // and brief dips in a decaying note do not rearm the same attack.
            double reference = 0, high = 0;
            for (int i = Window; i <= History - Window; i++)
            {
                var (level, transient) = SumWindow(i);
                reference = Math.Max(reference, level);
                high = Math.Max(high, transient);
            }
            // After a deliberate mute the next stroke may be much softer.
            double previous = SumWindow(Window).energy;
            bool muted = previous < floor * .25;
            bool rise = power > 1.5 * 1.5 * reference;
            bool pick = power > .60 * previous && power > .20 * reference && brightness > 2.4 * 2.4 * high;
            if (!muted && !rise && !pick) return false;
            _cooldown = History - 1;
            return true;
        }

        (double energy, double edge) SumWindow(int start)
        {
            double energy = 0, edge = 0;
            for (int i = start; i < start + Window; i++)
            {
                energy += _blocks[i].energy;
                edge += _blocks[i].edge;
            }
            return (energy, edge);
        }
    }

    public struct Spectrum { public float[] Mag; public double Df; }

    /// <summary>Signal analysis: FFT, pitch detection (YIN) and note/string checking by spectrum.</summary>
    public static class Dsp
    {
        sealed class Scratch
        {
            public float[] Dec = Array.Empty<float>();
            public float[] Re = Array.Empty<float>();
            public float[] Im = Array.Empty<float>();
            public float[] Ar = Array.Empty<float>();
            public float[] Ai = Array.Empty<float>();
            public float[] Br = Array.Empty<float>();
            public float[] Bi = Array.Empty<float>();
            public float[] Cr = Array.Empty<float>();
            public float[] Ci = Array.Empty<float>();
            public double[] Cs = Array.Empty<double>();
            public float[] D = Array.Empty<float>();
            public float[] Cm = Array.Empty<float>();
            public readonly List<int> Mins = new();
        }

        [ThreadStatic] static Scratch _scratch;
        static Scratch GetScratch() => _scratch ??= new Scratch();

        static T[] Ensure<T>(ref T[] buf, int len)
        {
            if (buf.Length < len) buf = new T[len];
            return buf;
        }

        public static void Fft(float[] re, float[] im) => Fft(re, im, re.Length);

        static void Fft(float[] re, float[] im, int n)
        {
            int j = 0;
            for (int i = 1; i < n; i++)
            {
                int bit = n >> 1;
                while ((j & bit) != 0) { j ^= bit; bit >>= 1; }
                j ^= bit;
                if (i < j)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }
            for (int length = 2; length <= n; length <<= 1)
            {
                double ang = -2.0 * Math.PI / length;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                int half = length >> 1;
                for (int i = 0; i < n; i += length)
                {
                    double cr = 1.0, ci = 0.0;
                    for (int k = 0; k < half; k++)
                    {
                        int a = i + k, b = a + half;
                        double xr = re[b] * cr - im[b] * ci;
                        double xi = re[b] * ci + im[b] * cr;
                        re[b] = (float)(re[a] - xr); im[b] = (float)(im[a] - xi);
                        re[a] += (float)xr; im[a] += (float)xi;
                        double nr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = nr;
                    }
                }
            }
        }

        /// <summary>Averages every f samples (simple decimation).</summary>
        public static float[] Decimate(float[] x, int f)
        {
            int n = x.Length / f;
            var o = new float[n];
            for (int i = 0; i < n; i++)
            {
                float s = 0;
                for (int k = 0; k < f; k++) s += x[i * f + k];
                o[i] = s / f;
            }
            return o;
        }

        static int DecimateInto(ReadOnlySpan<float> x, int f, ref float[] dst)
        {
            int n = x.Length / f;
            Ensure(ref dst, n);
            for (int i = 0; i < n; i++)
            {
                float s = 0;
                int baseIdx = i * f;
                for (int k = 0; k < f; k++) s += x[baseIdx + k];
                dst[i] = s / f;
            }
            return n;
        }

        /// <summary>Power-of-two decimation keeping the spectrum near 22-24 kHz for ~5.4-5.9 Hz/bin resolution.</summary>
        public static int SpectrumDecimation(double fs)
        {
            if (fs <= 26000.0) return 1;
            int dec = 2;
            while (fs / dec > 26000.0) dec <<= 1;
            return dec;
        }

        // The first string reaches E6 (1318.5 Hz) at fret 24. Leave room for bends.
        public const double MaxPitchHz = 1500.0;

        /// <summary>Fundamental frequency (Hz) with YIN, or 0 if there is no clear note.</summary>
        public static double Yin(float[] xIn, double fs, double fmin = 45.0, double fmax = MaxPitchHz, double thr = 0.15)
            => Yin(xIn.AsSpan(), fs, fmin, fmax, thr);

        /// <summary>Fundamental frequency (Hz) with YIN, or 0 if there is no clear note.</summary>
        public static double Yin(ReadOnlySpan<float> xIn, double fs, double fmin = 45.0, double fmax = MaxPitchHz, double thr = 0.15)
        {
            var sc = GetScratch();
            int dec = SpectrumDecimation(fs) * 2;
            int xLen = DecimateInto(xIn, dec, ref sc.Dec);
            var x = sc.Dec;
            double fd = fs / dec;
            double mean = 0;
            for (int i = 0; i < xLen; i++) mean += x[i];
            mean /= Math.Max(xLen, 1);
            for (int i = 0; i < xLen; i++) x[i] -= (float)mean;
            const int N = 512;
            int tmax = Math.Min((int)(fd / fmin), xLen - N);
            if (tmax < 16) return 0.0;
            double e = 0;
            for (int i = xLen - N; i < xLen; i++) e += x[i] * x[i];
            if (Math.Sqrt(e / N) < 0.003) return 0.0;
            int blen = N + tmax;
            int nfft = 1;
            while (nfft < N + blen) nfft <<= 1;
            var ar = Ensure(ref sc.Ar, nfft); var ai = Ensure(ref sc.Ai, nfft);
            var br = Ensure(ref sc.Br, nfft); var bi = Ensure(ref sc.Bi, nfft);
            Array.Clear(ar, N, nfft - N); Array.Clear(ai, 0, nfft);
            Array.Clear(br, blen, nfft - blen); Array.Clear(bi, 0, nfft);
            for (int i = 0; i < N; i++) ar[i] = x[i];
            for (int i = 0; i < blen; i++) br[i] = x[i];
            Fft(ar, ai, nfft); Fft(br, bi, nfft);
            var cr = Ensure(ref sc.Cr, nfft); var ci = Ensure(ref sc.Ci, nfft);
            for (int k = 0; k < nfft; k++)
            {
                float rr = ar[k] * br[k] + ai[k] * bi[k];
                float ii = ar[k] * bi[k] - ai[k] * br[k];
                cr[k] = rr; ci[k] = -ii;
            }
            Fft(cr, ci, nfft);
            var cs = Ensure(ref sc.Cs, blen + 1);
            cs[0] = 0;
            for (int i = 0; i < blen; i++) cs[i + 1] = cs[i] + x[i] * x[i];
            var d = Ensure(ref sc.D, tmax);
            d[0] = 0f;
            for (int tau = 1; tau < tmax; tau++)
                d[tau] = (float)(cs[N] + (cs[tau + N] - cs[tau]) - 2.0 * cr[tau] / nfft);
            var cm = Ensure(ref sc.Cm, tmax);
            cm[0] = 1f;
            double run = 0;
            for (int tau = 1; tau < tmax; tau++)
            {
                run += d[tau];
                cm[tau] = (float)(d[tau] * tau / Math.Max(run, 1e-12));
            }
            int tmin = Math.Max((int)(fd / fmax), 1);
            var mins = sc.Mins;
            mins.Clear();
            double best = 1e9;
            for (int i = tmin; i < tmax - 1; i++)
                if (cm[i] < cm[i - 1] && cm[i] <= cm[i + 1] && cm[i] < 0.4) { mins.Add(i); best = Math.Min(best, cm[i]); }
            if (mins.Count == 0) return 0.0;
            double lim = best + (best < thr ? 0.12 : 0.0);
            double t = mins[0];
            foreach (var i in mins) if (cm[i] <= lim) { t = i; break; }
            int ti = (int)t;
            if (ti > 0 && ti < tmax - 1)
            {
                // Normalization biases the parabola toward shorter periods, especially
                // at high frets. Refine on the raw difference if it has the same minimum.
                var curve = d[ti] <= d[ti - 1] && d[ti] <= d[ti + 1] ? d : cm;
                double y0 = curve[ti - 1], y1 = curve[ti], y2 = curve[ti + 1];
                double den = y0 - 2.0 * y1 + y2;
                if (den != 0.0) t += 0.5 * (y0 - y2) / den;
            }
            return fd / t;
        }

        /// <summary>Magnitude spectrum (Hann window) scaled by sample rate to keep ~5.86 Hz/bin resolution.</summary>
        public static Spectrum ComputeSpectrum(float[] xIn, double fs) => ComputeSpectrum(xIn.AsSpan(), fs);

        /// <summary>Magnitude spectrum (Hann window) scaled by sample rate to keep ~5.86 Hz/bin resolution.</summary>
        public static Spectrum ComputeSpectrum(ReadOnlySpan<float> xIn, double fs)
        {
            float[] mag = null;
            return ComputeSpectrumInto(xIn, fs, ref mag);
        }

        internal static Spectrum ComputeSpectrumInto(ReadOnlySpan<float> xIn, double fs, ref float[] magBuf)
        {
            var sc = GetScratch();
            int dec = SpectrumDecimation(fs);
            int xLen = DecimateInto(xIn, dec, ref sc.Dec);
            if (xLen < 2)
            {
                if (magBuf == null || magBuf.Length != 0) magBuf = Array.Empty<float>();
                return new Spectrum { Mag = magBuf, Df = 0.0 };
            }
            var x = sc.Dec;
            int n = 1;
            while (n * 2 <= xLen) n *= 2;
            var re = Ensure(ref sc.Re, n); var im = Ensure(ref sc.Im, n);
            Array.Clear(im, 0, n);
            double wsum = 0;
            int off = xLen - n;
            for (int i = 0; i < n; i++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (n - 1));
                re[i] = (float)(x[off + i] * w);
                wsum += w;
            }
            Fft(re, im, n);
            int half = n / 2;
            if (magBuf == null || magBuf.Length != half) magBuf = new float[half];
            var mag = magBuf;
            for (int k = 0; k < half; k++) mag[k] = (float)(Math.Sqrt(re[k] * re[k] + im[k] * im[k]) * 2.0 / wsum);
            return new Spectrum { Mag = mag, Df = (fs / dec) / n };
        }

        public static (bool ok, double peak, double med) Band(Spectrum sp, double f)
        {
            var mag = sp.Mag; double df = sp.Df;
            double half = Math.Max(f * 0.021, 6.0);
            int lo = Math.Max((int)Math.Ceiling((f - half) / df), 1);
            int hi = Math.Min((int)Math.Floor((f + half) / df), mag.Length - 1);
            if (hi < lo) lo = hi = Math.Clamp((int)Math.Round(f / df), 1, mag.Length - 1);
            int alo = Math.Max((int)Math.Ceiling((f - 90.0) / df), 1);
            int ahi = Math.Min((int)Math.Floor((f + 90.0) / df), mag.Length - 1);
            double peak = 0;
            for (int k = lo; k <= hi; k++)
            {
                bool localPeak = (k <= 1 || mag[k] >= mag[k - 1]) && (k >= mag.Length - 1 || mag[k] >= mag[k + 1]);
                if (localPeak && mag[k] > peak) peak = mag[k];
            }
            int count = 0;
            for (int k = alo; k <= ahi; k++) if (k < lo || k > hi) count++;
            Span<float> around = count <= 256 ? stackalloc float[count] : new float[count];
            int ai = 0;
            for (int k = alo; k <= ahi; k++) if (k < lo || k > hi) around[ai++] = mag[k];
            around.Sort();
            double med = count > 0 ? around[(int)(count * 0.25)] : 0.0;   // background level (25th percentile)
            return (hi >= lo && count > 0, peak, med);
        }

        /// <summary>Does a single target frequency sound in the spectrum (fundamental or wound-string harmonics)?</summary>
        public static bool NoteHeard(Spectrum sp, double f)
        {
            const double floor = 0.00035;
            var b = Band(sp, f);
            if (b.ok && b.peak >= Math.Max(3.5 * b.med, floor)) return true;
            // Bridge pickups attenuate wound-string fundamentals while 2nd/3rd harmonics ring strongly.
            if (f < 220.0 && b.ok && b.peak >= Math.Max(1.8 * b.med, 0.00018))
            {
                var h2 = Band(sp, f * 2.0);
                var h3 = Band(sp, f * 3.0);
                if (h2.ok && h2.peak >= Math.Max(4.5 * h2.med, floor) &&
                    h3.ok && h3.peak >= Math.Max(3.5 * h3.med, floor))
                    return true;
            }
            return false;
        }

        /// <summary>Do all the frequencies in freqs sound (fundamental or harmonics)?</summary>
        public static bool NotesHeard(Spectrum sp, IEnumerable<double> freqs)
        {
            foreach (var f in freqs)
                if (!NoteHeard(sp, f)) return false;
            return true;
        }

        public static string DiagnoseNotes(Spectrum sp, IEnumerable<double> freqs)
        {
            var parts = new List<string>();
            foreach (var f in freqs)
            {
                var b = Band(sp, f);
                double snr = b.med > 0 ? b.peak / b.med : 0;
                parts.Add(FormattableString.Invariant($"{f:F1}Hz:{b.peak:F5}/{snr:F1}x"));
            }
            return string.Join(" ", parts);
        }

        /// <summary>Open strings that ring even though the chord does not ask for them. unplayed = (string no., open midi).</summary>
        public static List<int> ExtraStrings(Spectrum sp, IEnumerable<int> expectedMidis, IEnumerable<(int s, int midi)> unplayed)
        {
            var o = new List<int>();
            var exp = expectedMidis.Select(m => Chords.MidiFreq(m)).ToList();
            foreach (var u in unplayed)
            {
                double f = Chords.MidiFreq(u.midi);
                bool skip = false;
                foreach (var e in exp)
                    for (int h = 1; h <= 4; h++)
                        if (Math.Abs(f / (e * h) - 1.0) < 0.04) skip = true;
                if (skip) continue;
                var b = Band(sp, f);
                if (b.ok && b.peak > Math.Max(8.0 * b.med, 0.0015)) o.Add(u.s);
            }
            return o;
        }
    }
}

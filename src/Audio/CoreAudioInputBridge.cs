using System;
using System.Threading;
using Godot;

namespace GuitarProGamer
{
    // One writer (capture IOProc), one reader (playback IOProc). Only the SPSC
    // ring and the clock correction cross threads. All buffers are preallocated.
    internal sealed class CoreAudioInputBridge
    {
        const int Taps = 32, Phases = 256;
        readonly Vector2[] _history = new Vector2[Taps];
        readonly float[] _kernel = new float[Taps * Phases];
        readonly Vector2[] _converted, _playback;
        readonly AsioRingBuffer _monitor;
        readonly double _step, _outputRate, _burst;
        readonly int _reserve;
        double _position, _correction, _filteredError;
        int _index, _priming;
        bool _first = true, _started;
        public int DelayFrames => _reserve + (int)Math.Ceiling(Taps / 2 / _step);

        public CoreAudioInputBridge(double inputRate, double outputRate, int inputBlock, int outputBlock, int maxFrames)
        {
            _step = inputRate / outputRate;
            _outputRate = outputRate;
            _burst = inputBlock / _step;
            // Keep at least one output callback of headroom after the first full read.
            _reserve = Math.Max(1, (int)Math.Ceiling(.001 * outputRate / outputBlock)) * outputBlock;
            _converted = new Vector2[(int)Math.Ceiling(maxFrames / (_step * .998)) + 1];
            _playback = new Vector2[maxFrames];
            _monitor = new AsioRingBuffer(Math.Max(32768, 4 * Math.Max(_converted.Length, maxFrames)));

            // Windowed sinc with a lower cutoff for downsampling. Preserve DC gain
            // for every fractional phase, including across callback boundaries.
            double cutoff = .94 / Math.Max(1, _step);
            for (int p = 0; p < Phases; p++)
            {
                double sum = 0;
                for (int j = 0; j < Taps; j++)
                {
                    double x = j - Taps / 2 + p / (double)Phases;
                    double a = Math.PI * x * cutoff;
                    double weight = (a == 0 ? 1 : Math.Sin(a) / a) * (.5 + .5 * Math.Cos(2 * Math.PI * x / Taps));
                    _kernel[p * Taps + j] = (float)weight;
                    sum += weight;
                }
                for (int j = 0; j < Taps; j++) _kernel[p * Taps + j] /= (float)sum;
            }
        }

        // Capture owns the source arrays. Feed the analyser at the DSP rate
        // immediately, without making it wait for the monitoring reserve.
        public void Push(float[][] input, int frames, AsioRingBuffer analysis)
        {
            double step = _step * (1 + Volatile.Read(ref _correction));
            int written = 0;
            for (int i = 0; i < frames; i++)
            {
                var sample = new Vector2(input[0][i], input.Length > 1 ? input[1][i] : input[0][i]);
                if (_first) { Array.Fill(_history, sample); _first = false; }
                _history[_index] = sample;
                while (_position < 1)
                {
                    int offset = (int)(_position * Phases) * Taps;
                    Vector2 value = default;
                    for (int j = 0; j < Taps; j++)
                        value += _history[(_index - j) & (Taps - 1)] * _kernel[offset + j];
                    _converted[written++] = value;
                    _position += step;
                }
                _index = (_index + 1) & (Taps - 1);
                _position -= 1;
            }
            analysis.WriteStereo(_converted, written);
            _monitor.WriteStereo(_converted, written);
        }

        // Playback owns the DSP input. Account for the whole input burst, even
        // when it spans many output callbacks. Never trim a normal large block.
        public int Pull(float[][] dst, int frames)
        {
            int queued = _monitor.Available;
            if (!_started && queued >= frames)
            {
                _started = _priming >= _reserve || queued >= frames + _reserve + _burst;
                _priming += frames;
            }

            int got = _started ? _monitor.Read(_playback, frames) : 0;
            if (got == frames)
            {
                // Smooth the sawtooth caused by unequal block sizes before
                // correcting small differences between the hardware clocks.
                double target = _reserve + (frames + _burst) / 2;
                double alpha = frames / (.15 * _outputRate + frames);
                _filteredError += alpha * (queued - target - _filteredError);
                Volatile.Write(ref _correction, Math.Clamp(_filteredError / (.5 * _outputRate), -.0015, .0015));
            }
            else if (_started)
            {
                _started = false;
                _priming = 0;
                _filteredError = 0;
                Volatile.Write(ref _correction, 0);
            }
            for (int i = 0; i < got; i++)
            {
                dst[0][i] = _playback[i].X;
                if (dst.Length > 1) dst[1][i] = _playback[i].Y;
            }
            if (got < frames)
                foreach (var channel in dst) Array.Clear(channel, got, frames - got);
            return got;
        }
    }
}

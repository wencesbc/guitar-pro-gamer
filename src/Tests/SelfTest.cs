using System;
using System.Linq;
using Godot;

namespace GuitarProGamer
{
    /// <summary>Headless checks: parsers, DSP and scoring. Run: godot-mono --headless --path . res://scenes/SelfTest.tscn</summary>
    public partial class SelfTest : Node
    {
        int fails;
        void Check(bool ok, string msg) { GD.Print((ok ? "  ok   " : "  FAIL ") + msg); if (!ok) fails++; }

        void LibraryChecks()
        {
            GD.Print("== library arrangements");
            var names = new System.Collections.Generic.List<string> { "Lead · full", "Lead · medium", "Lead · easy", "Bass" };
            var stats = new SongStats();
            stats.Tracks.Add(new TrackStat { Notes = 100, Npm = 300, Difficulty = 4, MaxFret = 17 });
            stats.Tracks.Add(new TrackStat { Notes = 70, Npm = 145, Difficulty = 2, MaxFret = 10 });
            stats.Tracks.Add(new TrackStat { Notes = 60, Npm = 100, Difficulty = 1, MaxFret = 5 });
            stats.Tracks.Add(new TrackStat { Notes = 10, Npm = 20, Difficulty = 1, Adapted = true });
            for (int skill = 0; skill < 3; skill++)
            {
                int expected = 2 - skill;
                Check(LibraryTracks.Choose(names, stats, skill, _ => true) == expected, $"level {skill} selects its arrangement");
                Check(LibraryTracks.Choose(names, null, skill, _ => true) == expected, $"level {skill} before analysis");
            }
            Check(LibraryTracks.Choose(names, stats, 2, LibraryTracks.Starter) == 2, "starter takes priority over skill");
            Check(LibraryTracks.Choose(names, stats, 0, t => t.Npm < 120 && t.MaxFret > 10) == -1, "same track must match all filters");
            stats.Tracks[2].ChordPct = 1;
            Check(LibraryTracks.Choose(names, stats, 0, LibraryTracks.Starter) == -1, "no chords or adapted bass in starter");
            Check(LibraryTracks.SearchText("AC/DC") == LibraryTracks.SearchText("acdc"), "artist punctuation");
        }

        void RocksmithChecks()
        {
            GD.Print("== Rocksmith library");
            var song = new CatalogEntry { Source = "psarc" };
            var json = """{"Entries":{"lead":{"Attributes":{"ArtistName":"Artist","SongName":"Sample","SongYear":2020,"SongAverageTempo":95.5,"SongLength":83}}}}""";
            Check(RocksmithCatalog.ReadMetadata(System.Text.Encoding.UTF8.GetBytes(json), song) &&
                song.Title == "Sample" && song.Artist == "Artist" && song.Year == "2020" &&
                song.Bpm == 95.5 && song.Duration == 83 && song.Unconverted, "manifest metadata is searchable without a playable track");
            var package = new Psarc { Names = new[] { "songs/arr/sample_vocals.xml", "songs/bin/generic/sample_lead.sng" } };
            Check(RsConverter.HasSng(package) && RsConverter.Arrangements(package).Count == 0, "vocals XML cannot supply guitar notes");
            package.Names = new[] { "songs/arr/sample_bass.xml", "songs/bin/generic/sample_bass.sng" };
            Check(RsConverter.Arrangements(package).Count == 1, "prefer convertible XML when both formats exist");

            package.Names = new[] { "songs/bin/macos/sample_lead.sng", "songs/bin/generic/sample_lead.sng", "songs/bin/generic/sample_vocals.sng" };
            Check(RsConverter.SngArrangements(package).Count == 1, "one SNG arrangement per platform pair");
            var plain = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17 };
            var iv = System.Linq.Enumerable.Repeat((byte)255, 16).ToArray();   // the counter must carry
            Check(RsSng.Ctr(RsSng.Ctr(plain, iv), iv).SequenceEqual(plain), "SNG cipher round trip");
            Check(RsSng.Parse(new byte[64], false).data == null, "reject damaged SNG");

            double e3 = Chords.MidiFreq(52);
            Check(Math.Abs(GameJudge.CentsVs(Chords.MidiFreq(54), e3, 2)) < 1 && Math.Abs(GameJudge.CentsVs(e3, e3, 2) + 200) < 1,
                "a bend aims at the bent pitch");
            var one = new System.Collections.Generic.List<SNote> { new(6, 12, 52) { Bend = 2 } };
            AnalysisResult Hz(int midi) => new() { F = Chords.MidiFreq(midi) };
            var listen = new BendListen { Until = 1 };
            Check(!listen.Feed(Hz(52), one, .1) && !listen.Feed(Hz(53), one, .2) && listen.Feed(Hz(54), one, .3) && listen.Ok, "a bend passes once it gets there");
            listen = new BendListen { Until = 1 };
            Check(!listen.Feed(Hz(52), one, .1) && listen.Feed(Hz(52), one, 1.1) && !listen.Ok, "not bending fails");
            Check(BendListen.Tolerance(.5) < 50, "not even a quarter bend can be skipped");

            var bent = new SSong { Tracks = { new STrack { Name = "t", Tuning = new() { 64, 59, 55, 50, 45, 40 }, Measures = { new SMeasure() },
                Events = { new SEvent { Tick = 960, Dur = 480, Notes = { new SNote(6, 12, 52) { Bend = 2 }, new SNote(5, 2, 47) } } } } } };
            string file = System.IO.Path.GetTempFileName();
            SongIO.Save(bent, file);
            var back = SongIO.LoadFile(file).song.Tracks[0].Events[0].Notes;
            System.IO.File.Delete(file);
            Check(back[0].Bend == 2 && back[1].Bend == 0 && back[0].Copy().Bend == 2, "bends survive saving");

            string dir = System.IO.Directory.CreateTempSubdirectory("gpg-catalog-").FullName;
            string[] paths = { "sample_m.psarc", "sample_p.psarc", "other_m.psarc", "other_m.psarc" };
            string converted = dir.PathJoin("sample_p");
            string output = converted.PathJoin("cancion.rsong");
            try
            {
                Check(RocksmithCatalog.Pending(paths, dir).Order().SequenceEqual(new[] { "other_m.psarc", "sample_p.psarc" }),
                    "one row per platform pair and keep standalone Mac packages");
                System.IO.Directory.CreateDirectory(converted);
                System.IO.File.WriteAllText(output, "");
                Check(RocksmithCatalog.Pending(paths, dir).Single() == "other_m.psarc", "a conversion replaces both platform entries");
            }
            finally
            {
                System.IO.File.Delete(output);
                if (System.IO.Directory.Exists(converted)) System.IO.Directory.Delete(converted);
                System.IO.Directory.Delete(dir);
            }

            string toolDir = System.IO.Directory.CreateTempSubdirectory("gpg-tools-").FullName;
            try
            {
                string[] winExts = { ".exe", ".cmd", ".bat", ".com" };
                string vgmCli = toolDir.PathJoin("vgmstream-cli.exe");
                string vgm123 = toolDir.PathJoin("vgmstream123.exe");
                System.IO.File.WriteAllText(vgm123, "");
                Check(RsConverter.FindExecutable(new[] { toolDir }, winExts, "vgmstream-cli", "vgmstream123")
                    .Equals(System.IO.Path.GetFullPath(vgm123), StringComparison.OrdinalIgnoreCase),
                    "tool finder falls back to second candidate");
                System.IO.File.WriteAllText(vgmCli, "");
                Check(RsConverter.FindExecutable(new[] { toolDir }, winExts, "vgmstream-cli", "vgmstream123")
                    .Equals(System.IO.Path.GetFullPath(vgmCli), StringComparison.OrdinalIgnoreCase),
                    "tool finder prefers first candidate with Windows extension");
                Check(RsConverter.FindExecutable(new[] { toolDir }, winExts, "nonexistent-tool") == "",
                    "tool finder returns empty string when missing");
            }
            finally
            {
                System.IO.Directory.Delete(toolDir, true);
            }

            Check(Ww2Ogg.Core.CodebookLibrary.AoTuV != null && Ww2Ogg.Core.CodebookLibrary.Default != null,
                "Ww2Ogg.Core embedded codebooks load");
            string badOgg = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"gpg-bad-{Guid.NewGuid():N}.ogg");
            try
            {
                using var badWem = new System.IO.MemoryStream(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
                bool ok = WemDecoder.TryConvertToOgg(badWem, badOgg, out string wemErr);
                Check(!ok && !string.IsNullOrEmpty(wemErr) && !System.IO.File.Exists(badOgg),
                    "WemDecoder rejects invalid input cleanly");
            }
            finally
            {
                try { if (System.IO.File.Exists(badOgg)) System.IO.File.Delete(badOgg); } catch { }
            }
        }

        void SongFolderChecks()
        {
            GD.Print("== songs folder");
            Check(I18n.ResolveLanguage("", []) == "en" && I18n.ResolveLanguage("bad", []) == "en", "default to English");
            Check(I18n.ResolveLanguage("es", []) == "es" && I18n.ResolveLanguage("es", ["--lang=en"]) == "en" &&
                I18n.ResolveLanguage("en", ["--lang=es", "--lang=bad"]) == "es", "saved language and valid command-line overrides");
            Check(LibraryTracks.SearchText("café") == LibraryTracks.SearchText("cafe"), "search ignores accents");
            string root = System.IO.Directory.CreateTempSubdirectory("gpg-folder-").FullName;
            string songs = root.PathJoin("songs"), outside = root.PathJoin("outside"), converted = outside.PathJoin("band_song");
            System.IO.Directory.CreateDirectory(converted);
            Check(SongFolder.PackagePath(converted).GetFile() == "song.rsong", "new packages use English filenames");
            System.IO.File.WriteAllText(outside.PathJoin("tune.gp5"), "one");
            System.IO.File.WriteAllText(converted.PathJoin("cancion.rsong"), "{}");
            System.IO.File.WriteAllText(converted.PathJoin("audio.ogg"), "audio");
            string before = SongFolder.Dir();
            Cfg.Set("songs_dir", songs, false);
            try
            {
                Check(SongFolder.ImportFolder(outside) == 0 && SongFolder.ImportFolder(outside) == 0 && SongFolder.Files(songs).Count() == 2,
                    "import a folder once, converted songs included");
                Check(System.IO.File.Exists(songs.PathJoin("band_song/audio.ogg")) && System.IO.File.Exists(outside.PathJoin("tune.gp5")),
                    "audio comes along and the original stays");
                System.IO.File.WriteAllText(outside.PathJoin("tune.gp5"), "two");
                Check(SongFolder.Import(outside.PathJoin("tune.gp5")).GetFile() == "tune (2).gp5", "a different song with the same name is kept");
                Check(SongFolder.Import(songs.PathJoin("tune.gp5")) == songs.PathJoin("tune.gp5"), "a song of the folder is not copied again");
                Check(SongCatalog.KeyFor(songs.PathJoin("loose.rsong")) == "loose.rsong" &&
                    SongCatalog.KeyFor(songs.PathJoin("band_song/song.rsong")) == "band_song.rsong" &&
                    SongCatalog.KeyFor(songs.PathJoin("band_song/cancion.rsong")) == "band_song.rsong", "progress keys");
                Check(SongFolder.PackagePath(converted).GetFile() == "cancion.rsong", "update existing packages in place");
                string old = songs.PathJoin("00_cuerdas_al_aire.gp5");
                System.IO.File.WriteAllText(old, "edited");
                Check(SongFolder.UpdatedLesson(old) == old, "leave a customized lesson untouched");
            }
            finally
            {
                Cfg.Set("songs_dir", before, false);
                System.IO.Directory.Delete(root, true);
            }
        }

        void TuningChecks()
        {
            GD.Print("== guided tuner");
            var guide = new TuningGuide(Chords.KnownTunings[0].midis);
            double time = 0, low = guide.Target;
            void Feed(double hz, int n)
            {
                for (int j = 0; j < n; j++) guide.Read(hz, time += 0.08);
            }
            Feed(low, 6);
            Feed(0, 20);
            Check(guide.Count == 0 && guide.Progress == 0 && guide.Cents == null, "silence cannot confirm a pluck");
            Feed(low, 6);
            time += 1;
            Feed(low, 6);
            Check(guide.Count == 0, "a gap breaks the hold");
            Feed(low * 2, 15);
            Check(guide.Count == 0 && guide.Cents > 1100, "wrong octave is rejected");
            Feed(110, 15);
            Check(guide.Count == 0 && guide.Other == 1, "recognize the fifth string");
            Feed(low * 0.99, 15);
            Check(guide.Count == 0 && guide.Cents < -7, "low note needs tightening");
            Feed(low * 1.01, 15);
            Check(guide.Count == 0 && guide.Cents > 7, "high note needs loosening");
            guide.Select(0);
            for (int i = 0; i < 6; i++)
            {
                double hz = guide.Target;
                var x = new float[4096];
                for (int k = 0; k < x.Length; k++)
                {
                    double phase = Math.Tau * hz * k / 48000;
                    x[k] = (float)(0.5 * Math.Sin(phase) + 0.2 * Math.Sin(2 * phase));
                }
                Feed(Dsp.Yin(x, 48000), 10);
                Check(guide.Count == i + 1 && guide.Done[i], $"confirm string {6-i} from synthetic audio");
            }
            guide.Select(3);
            Check(guide.Count == 5 && !guide.Done[3], "recheck just one string");
            Feed(guide.Target, 10);
            Check(guide.Count == 6, "finish after rechecking");
            var drop = new TuningGuide(Chords.KnownTunings[3].midis);
            Check(Math.Abs(drop.Target - 73.416) < 0.01, "Drop D uses its actual low note");
            drop.Read(low, 0);
            Check(drop.Cents > 190 && drop.Cents < TuningGuide.AdjustmentLimit, "guide the adjustment from standard E to Drop D");
        }

        void NavChecks()
        {
            GD.Print("== guitar menu navigation");
            const double fs = 48000; int[] tun = { 40, 45, 50, 55, 59, 64 };
            // plucks[i] = (string index 0..5 from the 6th, seconds since it was plucked); the window ends "now"
            Spectrum Sp(params (int s, double age)[] plucks)
            {
                var x = new float[8192];
                var rnd = new Random(3);
                for (int k = 0; k < x.Length; k++)
                {
                    double t = (k - x.Length) / fs, v = 0.0005 * (rnd.NextDouble() * 2 - 1);
                    foreach (var (s, age) in plucks)
                    {
                        double ts = t + age; if (ts < 0) continue;
                        double f = Chords.MidiFreq(tun[s]);
                        for (int h = 1; h <= 6; h++) v += 0.05 / h * Math.Exp(-ts * 1.5) * Math.Sin(2 * Math.PI * f * h * ts);
                    }
                    x[k] = (float)v;
                }
                return Dsp.ComputeSpectrum(x, fs);
            }
            var quiet = Sp();
            Check(GuitarNav.Classify(quiet, Sp((0, 0.17)), tun) == GuitarNav.Move.Next, "6th string = forward");
            Check(GuitarNav.Classify(quiet, Sp((5, 0.17)), tun) == GuitarNav.Move.Prev, "1st string = back");
            Check(GuitarNav.Classify(quiet, Sp((0, 0.17), (1, 0.17), (2, 0.16), (3, 0.16), (4, 0.15), (5, 0.15)), tun) == GuitarNav.Move.Enter, "strum = enter");
            Check(GuitarNav.Classify(quiet, Sp((2, 0.17)), tun) == GuitarNav.Move.None, "another string = nothing");
            Check(GuitarNav.Classify(quiet, quiet, tun) == GuitarNav.Move.None, "silence = nothing");
            // the 6th string still rings from 0.6 s ago and now the 1st is plucked
            Check(GuitarNav.Classify(Sp((0, 0.43)), Sp((0, 0.6), (5, 0.17)), tun) == GuitarNav.Move.Prev, "1st string over a ringing 6th = back");
            // a strum still rings and the 6th is plucked again
            var ring = new[] { (0, 0.8), (1, 0.8), (2, 0.8), (3, 0.8), (4, 0.8), (5, 0.8) };
            var ringPre = ring.Select(p => (p.Item1, p.Item2 - 0.17)).ToArray();
            Check(GuitarNav.Classify(Sp(ringPre), Sp(ring.Append((5, 0.17)).ToArray()), tun) != GuitarNav.Move.Enter, "ringing strum is not a new enter");
        }

        void EditorChecks()
        {
            GD.Print("== editor");
            var song = SongEdit.NewSong("Edit test", 120, 4);
            var t = song.Tracks[0];
            SongEdit.SetNote(t, 960, 6, 3, 480);
            SongEdit.SetNote(t, 960, 5, 2, 480);
            SongEdit.SetNote(t, 960, 1, 3, 480);
            SongEdit.SetNote(t, 960, 4, 0, 480);
            SongEdit.SetNote(t, 1440, 2, 1, 480);
            Check(t.Events.Count == 2 && t.Events[0].Notes.Count == 4 && t.Events[0].Notes[0].Midi == 43, "notes added, midi from the tuning");
            Check(t.Events[0].Chord != "", $"chord named: {t.Events[0].Chord}");
            SongEdit.SetNote(t, 1440, 2, 12, 480);
            Check(SongEdit.NoteAt(t, 1440, 2).Fret == 12 && SongEdit.NoteAt(t, 1440, 2).Midi == 71, "fret changed");
            Check(SongEdit.MoveNote(t, 1440, 2, 4800, 3) && SongEdit.NoteAt(t, 4800, 3) != null && SongEdit.EventAt(t, 1440) == null, "note moved to another bar and string");
            Check(SongEdit.EventAt(t, 4800).Measure == 2, "bar number follows the note");
            Check(!SongEdit.MoveNote(t, 960, 6, 960, 5), "cannot move onto a taken cell");
            var snap = SongEdit.Snapshot(t);
            Check(SongEdit.RemoveNote(t, 4800, 3) && t.Events.Count == 1, "note removed, empty event dropped");
            SongEdit.Restore(t, snap);
            Check(t.Events.Count == 2, "undo restores");
            Check(SongEdit.Snap(t, 1300, 480) == 1440 && SongEdit.Snap(t, 99999, 480) == t.EndTick - 480, "snap to the grid, inside the song");
            Check(SongEdit.RemoveLastMeasure(song) && t.Measures.Count == 3, "empty last bar removed");
            SongEdit.AddMeasure(song);
            Check(t.Measures.Count == 4 && t.Measures[^1].Start == 960 + 3 * 3840, "bar added");
            var clip = SongEdit.CopyMeasure(t, t.Measures[0]);
            SongEdit.PasteMeasure(t, t.Measures[2], clip);
            Check(SongEdit.EventAt(t, 960 + 2 * 3840)?.Notes.Count == 4, "bar copied and pasted");
            // save, audio and reload
            string dir = ProjectSettings.GlobalizePath("user://edit_test");
            DirAccess.MakeDirRecursiveAbsolute(dir);
            song.Path = dir.PathJoin("song.rsong");
            Check(SongEdit.Save(song) == "", "saved");
            string wav = dir.PathJoin("src.wav");
            var w = new AudioStreamWav { Format = AudioStreamWav.FormatEnum.Format16Bits, MixRate = 8000, Data = new byte[16000] };
            w.SaveToWav(wav);
            string ae = SongEdit.AttachAudio(song, wav);
            Check(ae == "" && song.HasAudio, $"audio attached {ae}");
            SongEdit.SetBpm(song, 100); SongEdit.ShiftAudio(song, 1.5);
            Check(Math.Abs(song.AudioTimeAt(960) - 1.5) < 1e-6 && Math.Abs(song.AudioTimeAt(960 + 960 * 4) - (1.5 + 2.4)) < 1e-6, "audio sync: offset and tempo");
            Check(SongEdit.Save(song) == "", "saved with audio");
            var (re, err) = SongLoader.Load(song.Path);
            Check(re != null && re.HasAudio && re.Tracks[0].Events.Count == t.Events.Count && Math.Abs(re.AudioTimeAt(960) - 1.5) < 1e-3 && re.BpmAt(2000) == 100, $"reloaded the same {err}");
            foreach (var f in DirAccess.GetFilesAt(dir)) DirAccess.RemoveAbsolute(dir.PathJoin(f));
            DirAccess.RemoveAbsolute(dir);
        }

        void AsioGameTimingChecks()
        {
            foreach (var (rate, size, skipped) in new[] {
                (44100, 64, 17), (48000, 64, 18), (48000, 512, 3), (48000, 1024, 3),
                (96000, 128, 18), (192000, 256, 18) })
            {
                var queue = new AsioGameQueue(rate, size);
                var input = new Vector2[size];
                var output = new Vector2[size];
                input[0] = Vector2.One;
                double predicted = queue.LatencySeconds;
                int silent = 0;
                for (; silent <= skipped; silent++)
                {
                    queue.WriteStereo(input, size);
                    input[0] = Vector2.Zero;
                    if (queue.Read(output) != 0) break;
                }
                double elapsed = (double)silent * size / rate;
                Check(silent == skipped && output[0] == Vector2.One && predicted == elapsed &&
                    queue.LatencySeconds == elapsed, $"ASIO impulse delay at {rate} Hz / {size}: {elapsed * 1000:F2} ms");
            }

            var batched = new AsioGameQueue(48000, 64);
            var batch = new Vector2[1600];
            var block = new Vector2[64];
            batched.WriteStereo(batch, batch.Length);
            batched.Read(block);
            double delay = batched.LatencySeconds;
            batched.Read(block);
            Check(delay == .032 && batched.LatencySeconds == delay, "ASIO batch overfill counted without per-callback jitter");
            while (batched.Available > 0) batched.Read(block);
            batched.Read(block);
            Check(!batched.Primed && batched.Underruns == 1 && batched.LatencySeconds == .024,
                "ASIO underrun resets the delay estimate");
            batched.WriteStereo(batch, 1280);
            batched.Read(block);
            Check(batched.Primed && batched.LatencySeconds == 1216.0 / 48000, "ASIO re-prime measures the new queue");
            batched.WriteStereo(batch, 384);
            batched.Read(block);
            double adjusted = batched.LatencySeconds;
            for (int i = 0; i < 1000; i++)
            {
                batched.WriteStereo(batch, block.Length);
                batched.Read(block);
            }
            Check(adjusted > 1216.0 / 48000 && adjusted < delay && Math.Abs(batched.LatencySeconds - delay) < .0001,
                "ASIO delay follows a sustained queue change smoothly");
        }

        void AsioChecks()
        {
            GD.Print("== asio");
            AsioGameTimingChecks();
            var formats = new[]
            {
                (AsioSampleType.Int16LSB, 1e-3f),
                (AsioSampleType.Int24LSB, 1e-5f),
                (AsioSampleType.Int32LSB, 1e-5f),
                (AsioSampleType.Float32LSB, 1e-6f),
                (AsioSampleType.Float64LSB, 1e-6f),
                (AsioSampleType.Int32LSB16, 1e-3f),
                (AsioSampleType.Int32LSB18, 1e-4f),
                (AsioSampleType.Int32LSB20, 1e-4f),
                (AsioSampleType.Int32LSB24, 1e-5f),
                (AsioSampleType.Int16MSB, 1e-3f),
                (AsioSampleType.Int24MSB, 1e-5f),
                (AsioSampleType.Int32MSB, 1e-5f),
                (AsioSampleType.Float32MSB, 1e-6f),
            };
            float[] input = { -1.0f, -0.5f, 0.0f, 0.25f, 0.99f };
            foreach (var (fmt, tol) in formats)
            {
                int bps = AsioSampleConvert.BytesPerSample(fmt);
                var raw = new byte[input.Length * bps];
                var output = new float[input.Length];
                AsioSampleConvert.WriteFromFloat(fmt, input, raw, input.Length);
                AsioSampleConvert.ReadToFloat(fmt, raw, output, input.Length);
                bool ok = Enumerable.Range(0, input.Length).All(i => Math.Abs(output[i] - input[i]) <= tol);
                Check(ok, $"asio sample round trip {fmt}");
            }

            var ring = new AsioRingBuffer(4);
            ring.WriteMono(new[] { 0.1f, 0.2f, 0.3f }, 3);
            var outBuf = new Vector2[2];
            int got = ring.Read(outBuf, 2);
            Check(got == 2 && Math.Abs(outBuf[0].X - 0.1f) < 1e-6f && Math.Abs(outBuf[1].Y - 0.2f) < 1e-6f, "asio ring partial read");
            ring.WriteStereo(new[] { 0.4f, 0.5f, 0.6f, 0.7f }, new[] { -0.4f, -0.5f, -0.6f, -0.7f }, 4);
            Check(ring.Dropped == 1, "asio ring overflow counts dropped frames");
            var wrap = new Vector2[4];
            got = ring.Read(wrap, 4);
            Check(got == 4 && Math.Abs(wrap[0].X - 0.3f) < 1e-6f && Math.Abs(wrap[1].X - 0.4f) < 1e-6f &&
                Math.Abs(wrap[1].Y + 0.4f) < 1e-6f && Math.Abs(wrap[3].X - 0.6f) < 1e-6f, "asio ring wrap-around stereo");
            ring.Clear();
            Check(ring.Dropped == 0 && ring.Read(wrap, 4) == 0, "asio ring clear");

            var chans = new[]
            {
                new AsioChannelDesc(0, true, "Analogue 1", AsioSampleType.Int32LSB, 0),
                new AsioChannelDesc(1, true, "Analogue 2", AsioSampleType.Int32LSB, 0),
                new AsioChannelDesc(2, true, "SPDIF L", AsioSampleType.Int32LSB, 1),
            };
            var choices = AsioChannelChoice.BuildInputChoices(chans);
            Check(choices.Count == 4 && choices[0].Id == "0" && choices[2].Id == "2" && choices[3].Id == "0+1", "asio channel choices mono and stereo pairs");
            var pair = AsioChannelChoice.Resolve(chans, "0+1");
            Check(pair.IsStereo && pair.Left == 0 && pair.Right == 1, "asio channel resolve stereo pair");
            var fallback = AsioChannelChoice.Resolve(chans, "99");
            Check(!fallback.IsStereo && fallback.Left == 0 && fallback.Id == "0", "asio channel resolve out-of-range fallback");
            var badPair = AsioChannelChoice.Resolve(chans, "1+9");
            Check(!badPair.IsStereo && badPair.Left == 0, "asio channel resolve invalid pair fallback");

            var outMono = AsioChannelChoice.BuildOutputChoices(new[] { new AsioChannelDesc(0, false, "Mono Out", AsioSampleType.Int32LSB, 0) });
            Check(outMono.Count == 1 && outMono[0].Id == "0" && !outMono[0].IsStereo, "asio output choices single mono");
            var outDescs = new[]
            {
                new AsioChannelDesc(0, false, "Out 1", AsioSampleType.Int32LSB, 0),
                new AsioChannelDesc(1, false, "Out 2", AsioSampleType.Int32LSB, 0),
                new AsioChannelDesc(2, false, "Out 3", AsioSampleType.Int32LSB, 1),
                new AsioChannelDesc(3, false, "Out 4", AsioSampleType.Int32LSB, 1),
            };
            var outPairs = AsioChannelChoice.BuildOutputChoices(outDescs);
            Check(outPairs.Count == 2 && outPairs[0].Id == "0+1" && outPairs[1].Id == "2+3", "asio output choices stereo pairs");
            var outFallback = AsioChannelChoice.ResolveOutput(outDescs, "9+10");
            Check(outFallback.IsStereo && outFallback.Left == 0 && outFallback.Right == 1 && outFallback.Id == "0+1", "asio output resolve fallback");

            foreach (double sr in new[] { 44100.0, 48000.0, 96000.0 })
            {
                foreach (string preset in new[] { "Clean", "Crunch", "Metal" })
                {
                    var dsp = new AmpDsp();
                    dsp.Prepare(sr);
                    var prm = new System.Collections.Generic.Dictionary<string, double>();
                    foreach (var p in AudioEngine.Params) prm[p.key] = p.def;
                    foreach (var kv in AudioEngine.Presets[preset]) prm[kv.Key] = kv.Value;
                    dsp.SetParams(prm, false);
                    var inL = new float[2048];
                    var outL = new float[2048];
                    var outR = new float[2048];
                    for (int i = 0; i < inL.Length; i++) inL[i] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 110.0 * i / sr));
                    dsp.Process(inL, null, 1, outL, outR, inL.Length);
                    bool bounded = true;
                    float peak = 0f;
                    for (int i = 0; i < outL.Length; i++)
                    {
                        if (!float.IsFinite(outL[i]) || !float.IsFinite(outR[i]) || MathF.Abs(outL[i]) > 0.9501f || MathF.Abs(outR[i]) > 0.9501f)
                            bounded = false;
                        peak = MathF.Max(peak, MathF.Max(MathF.Abs(outL[i]), MathF.Abs(outR[i])));
                    }
                    Check(bounded && peak > 0.01f, $"amp dsp {preset} at {sr} Hz bounded peak={peak:F3}");

                    dsp.SetMuted(true);
                    dsp.Process(inL, null, 1, outL, outR, inL.Length);
                    float tailPeak = MathF.Max(MathF.Abs(outL[^1]), MathF.Abs(outR[^1]));
                    Check(tailPeak < 1e-4f, $"amp dsp {preset} mute ramp at {sr} Hz");
                }
            }
        }

        internal static void CoreAudioChecks(Action<bool, string> Check)
        {
            GD.Print("== coreaudio");
            Check(CoreAudioNative.BufferListHeaderSize == IntPtr.Size && CoreAudioNative.BufferStride == 8 + IntPtr.Size,
                "coreaudio AudioBufferList layout matches 64-bit alignment");

            // Interleaved stereo [2], non-interleaved stereo [1, 1], and multi-stream [2, 2]
            var interMap = CoreAudioSession.BuildChannelMap(new[] { 2 });
            Check(interMap.Length == 2 &&
                interMap[0] == new CoreAudioChannelLoc(0, 0, 2) &&
                interMap[1] == new CoreAudioChannelLoc(0, 1, 2),
                "coreaudio interleaved stereo channel map");
            var nonInterMap = CoreAudioSession.BuildChannelMap(new[] { 1, 1 });
            Check(nonInterMap.Length == 2 &&
                nonInterMap[0] == new CoreAudioChannelLoc(0, 0, 1) &&
                nonInterMap[1] == new CoreAudioChannelLoc(1, 0, 1),
                "coreaudio non-interleaved stereo channel map");
            var multiMap = CoreAudioSession.BuildChannelMap(new[] { 2, 2 });
            Check(multiMap.Length == 4 &&
                multiMap[2] == new CoreAudioChannelLoc(1, 0, 2) &&
                multiMap[3] == new CoreAudioChannelLoc(1, 1, 2),
                "coreaudio multi-stream channel map");
            Check(CoreAudioSession.BuildChannelMap(null).Length == 0, "coreaudio empty channel map");

            // Deinterleave & interleave round trip
            float[] interleavedIn = { 0.1f, -0.1f, 0.2f, -0.2f, 0.3f, -0.3f };
            var ch0 = new float[3];
            var ch1 = new float[3];
            CoreAudioSession.DeinterleaveChannel(interleavedIn, 0, 2, ch0, 3);
            CoreAudioSession.DeinterleaveChannel(interleavedIn, 1, 2, ch1, 3);
            Check(MathF.Abs(ch0[0] - 0.1f) < 1e-6f && MathF.Abs(ch0[2] - 0.3f) < 1e-6f &&
                MathF.Abs(ch1[1] + 0.2f) < 1e-6f, "coreaudio deinterleave extracts target channel");
            var interleavedOut = new float[12]; // 3 frames x 4 channels
            CoreAudioSession.InterleaveStereo(ch0, ch1, 2, 3, 4, interleavedOut, 3);
            Check(interleavedOut[0] == 0f && interleavedOut[1] == 0f &&
                MathF.Abs(interleavedOut[2] - 0.1f) < 1e-6f && MathF.Abs(interleavedOut[3] + 0.1f) < 1e-6f &&
                MathF.Abs(interleavedOut[10] - 0.3f) < 1e-6f && MathF.Abs(interleavedOut[11] + 0.3f) < 1e-6f,
                "coreaudio interleave targets channels and silences unused channels");

            // Sample rate and buffer size negotiation helpers
            double[] ranges = { 44100.0, 44100.0, 48000.0, 48000.0, 96000.0, 96000.0 };
            Check(CoreAudioSession.PickSupportedSampleRate(ranges, 96000, 48000) == 96000.0 &&
                CoreAudioSession.PickSupportedSampleRate(ranges, 192000, 48000) == 48000.0 &&
                CoreAudioSession.PickSupportedSampleRate(ranges, 0, 44100) == 44100.0,
                "coreaudio sample rate negotiation honors supported ranges");
            Check(CoreAudioSession.ClampBufferSize(128, 32, 1024, 512) == 128 &&
                CoreAudioSession.ClampBufferSize(16, 64, 1024, 512) == 64 &&
                CoreAudioSession.ClampBufferSize(0, 64, 1024, 512) == 512,
                "coreaudio buffer size clamping respects hardware range");

            var inDescs = CoreAudioSession.BuildChannelDescs(2, true, i => i == 0 ? "Inst 1" : "");
            var inChoices = AsioChannelChoice.BuildInputChoices(inDescs);
            Check(inDescs.Length == 2 && inDescs[0].Name == "Inst 1" && inDescs[1].Name == "In 2" &&
                inChoices.Count == 3 && inChoices[2].Id == "0+1",
                "coreaudio channel descriptors integrate with AsioChannelChoice");

            // Schedule capture and playback independently, including blocks that
            // span many playback callbacks. A continuous stereo signal must not
            // acquire gaps, change channels, or be consumed at the wrong rate.
            void Split(double inputRate, int inputBlock, double outputRate, int outputBlock, double drift = 0)
            {
                var bridge = new CoreAudioInputBridge(inputRate, outputRate, inputBlock, outputBlock, Math.Max(inputBlock, outputBlock));
                var input = new[] { new float[inputBlock], new float[inputBlock] };
                var monitor = new[] { new float[outputBlock], new float[outputBlock] };
                var analysis = new AsioRingBuffer(16384);
                var scratch = new Vector2[analysis.Capacity];
                Array.Fill(input[0], .25f);
                Array.Fill(input[1], -.75f);
                int supplied = 0, analysed = 0, missing = 0, start = -1;
                bool stereo = true;
                for (int frame = 0; frame < outputRate * 10; frame += outputBlock)
                {
                    while (supplied * outputRate <= frame * inputRate * (1 + drift))
                    {
                        bridge.Push(input, inputBlock, analysis);
                        supplied += inputBlock;
                        analysed += analysis.Read(scratch);
                    }
                    int got = bridge.Pull(monitor, outputBlock);
                    if (got > 0 && start < 0) start = frame;
                    if (start >= 0) missing += outputBlock - got;
                    for (int i = 0; i < got; i++)
                        stereo &= Math.Abs(monitor[0][i] - .25f) < .00001f && Math.Abs(monitor[1][i] + .75f) < .00001f;
                }
                int burst = (int)Math.Ceiling(inputBlock * outputRate / inputRate);
                Check(start >= 0 && start <= burst + outputBlock + bridge.DelayFrames && missing == 0 &&
                      stereo && analysis.Dropped == 0 && Math.Abs(analysed - outputRate * 10) <= burst + 2 * outputBlock,
                    $"coreaudio split {inputRate}/{inputBlock} to {outputRate}/{outputBlock}, drift {drift}, start {start}, missing {missing}, analysed {analysed}");
            }
            Split(48000, 128, 48000, 128);
            Split(44100, 128, 48000, 128);
            Split(48000, 1024, 48000, 128);
            Split(96000, 64, 44100, 512, .0002);
            Split(44100, 1024, 192000, 32, -.0002);

            var split = new CoreAudioInputBridge(48000, 48000, 128, 128, 128);
            var capture = new[] { new float[128] };
            var playback = new[] { new float[128] };
            var analyser = new AsioRingBuffer();
            Array.Fill(capture[0], .25f);
            split.Push(capture, 128, analyser);
            split.Pull(playback, 128);
            split.Push(capture, 128, analyser);
            int received = split.Pull(playback, 128);
            Array.Fill(capture[0], .75f);
            split.Push(capture, 128, analyser);
            Check(received == 128 && playback[0].All(x => Math.Abs(x - .25f) < .00001f),
                "coreaudio capture cannot overwrite a monitor block in use");

            bool supported = CoreAudioSession.IsSupported;
            Check(supported == OperatingSystem.IsMacOS(), "coreaudio HAL loads on macOS only");
            var probedIn = CoreAudioSession.ListInputDevices();
            var probedOut = CoreAudioSession.ListOutputDevices();
            Check(probedIn != null && probedOut != null,
                $"coreaudio probe safe without throwing (supported={supported}, in={probedIn?.Length}, out={probedOut?.Length})");
        }

        void JackChecks()
        {
            GD.Print("== jack");
            var groups = JackSession.GroupPorts(new[]
            {
                "Scarlett 2i2 3rd Gen 0:capture_AUX0",
                "",
                "   ",
                "Scarlett 2i2 3rd Gen 0:capture_AUX1",
                "system:capture_1",
                "system:capture_2",
            });
            Check(groups.Count == 2 &&
                groups[0].Name == "Scarlett 2i2 3rd Gen 0" &&
                groups[0].Ports.SequenceEqual(new[] { "Scarlett 2i2 3rd Gen 0:capture_AUX0", "Scarlett 2i2 3rd Gen 0:capture_AUX1" }) &&
                groups[1].Name == "system" &&
                groups[1].Ports.SequenceEqual(new[] { "system:capture_1", "system:capture_2" }),
                "jack port grouping handles PipeWire and JACK2 clients");

            var inDescs = JackSession.BuildChannelDescs(groups[0], true);
            Check(inDescs.Length == 2 && inDescs[0].IsInput && inDescs[0].Name == "capture_AUX0" && inDescs[1].Name == "capture_AUX1",
                "jack input channel descriptors strip client prefix");
            var inChoices = AsioChannelChoice.BuildInputChoices(inDescs);
            Check(inChoices.Count == 3 && inChoices[0].Id == "0" && inChoices[1].Id == "1" && inChoices[2].Id == "0+1",
                "jack input choices expose mono and stereo pair");
            var inCh1 = AsioChannelChoice.Resolve(inDescs, "1");
            Check(!inCh1.IsStereo && inCh1.Left == 1 && inCh1.Id == "1", "jack input channel resolve mono");
            var inPair = AsioChannelChoice.Resolve(inDescs, "0+1");
            Check(inPair.IsStereo && inPair.Left == 0 && inPair.Right == 1, "jack input channel resolve stereo pair");

            var outGroups = JackSession.GroupPorts(new[]
            {
                "Scarlett 2i2 3rd Gen Headphones / Line 1-2:playback_FL",
                "Scarlett 2i2 3rd Gen Headphones / Line 1-2:playback_FR",
            });
            var outDescs = JackSession.BuildChannelDescs(outGroups[0], false);
            var outChoices = AsioChannelChoice.BuildOutputChoices(outDescs);
            var outPair = AsioChannelChoice.ResolveOutput(outDescs, "0+1");
            Check(outDescs.Length == 2 && !outDescs[0].IsInput && outDescs[0].Name == "playback_FL" &&
                outChoices.Count == 1 && outChoices[0].Id == "0+1" && outPair.IsStereo && outPair.Left == 0 && outPair.Right == 1,
                "jack output descriptors resolve stereo playback pair");

            var emptyDescs = JackSession.BuildChannelDescs(new JackDeviceGroup("empty", Array.Empty<string>()), true);
            Check(emptyDescs.Length == 0 && JackSession.GroupPorts(null).Count == 0, "jack helpers handle empty inputs");
            Check(JackSession.BuildPipeWireLatencySpec(64, 48000) == "64/48000" &&
                JackSession.BuildPipeWireLatencySpec(0, 96000) == "128/96000" &&
                JackSession.BuildPipeWireLatencySpec(256, 0) == "256/48000" &&
                JackSession.BuildPipeWireLatencySpec(0, 0) == null,
                "jack PipeWire latency spec formats buffer and sample rate");
            if (OperatingSystem.IsLinux())
            {
                const string envKey = "GPG_TEST_NATIVE_ENV";
                JackNative.SetNativeEnv(envKey, "64/96000");
                bool setOk = JackNative.GetNativeEnv(envKey) == "64/96000";
                JackNative.SetNativeEnv(envKey, null);
                bool unsetOk = JackNative.GetNativeEnv(envKey) == null;
                Check(setOk && unsetOk, "jack native POSIX setenv/unsetenv round trip");
            }

            bool supported = JackSession.IsSupported;
            var probedIn = JackSession.ListInputDevices();
            var probedOut = JackSession.ListOutputDevices();
            Check(probedIn != null && probedOut != null,
                $"jack probe safe without throwing (supported={supported}, in={probedIn?.Length}, out={probedOut?.Length})");
        }

        void AttackChecks()
        {
            GD.Print("== repeated notes");
            foreach (int fs in new[] { 44100, 48000, 96000 })
            {
                var detector = new AttackDetector();
                var block = new float[(int)Math.Round(fs * AttackDetector.BlockSeconds)];
                int attacks = 0;
                for (int k = 0; k < 160; k++)
                {
                    for (int j = 0; j < block.Length; j++)
                    {
                        double t = (k * block.Length + j) / (double)fs;
                        double phase = 2 * Math.PI * 82.41 * t;
                        double amp = .1 * Math.Exp(-t) * (1 + .18 * Math.Cos(2 * Math.PI * 6 * t));
                        if (k >= 44 && k < 49) amp *= .2;
                        if (k >= 120 && k < 126) amp = 0;
                        if (k >= 126) amp *= .45;
                        // A new pick transient at the same pitch and volume.
                        double pick = k >= 80 && k < 82 ? .2 * Math.Sin(phase * 32) : 0;
                        block[j] = (float)(amp * (Math.Sin(phase) + pick));
                    }
                    if (detector.Push(block, .004)) attacks++;
                    if (k == 79) Check(attacks == 1, $"ringing and brief level dip count once at {fs} Hz");
                    if (k == 119) Check(attacks == 2, $"re-pick without silence at {fs} Hz");
                }
                Check(attacks == 3, $"softer attack after muting at {fs} Hz");
            }
        }

        void RepeatedTargetChecks()
        {
            // At 160 BPM the next eighth note would reach the strings before
            // the 200 ms Learn window closes.
            var song = SongEdit.NewSong("Repeated fret", 160, 1);
            var track = song.Tracks[0];
            for (int i = 0; i < 3; i++)
                track.Events.Add(new SEvent { Tick = 960 + i * 480, Dur = 480, Notes = new() { new SNote(5, 2, 47) } });
            var p = new SongPlayer { WaitMode = true };
            p.SetSong(song);
            p.SetTrack(track);
            p.Play(false);
            p.Waiting = p.HasSync = true;
            p.ArmedTime = 10;
            p.SyncTps = 2560;
            p.Pos = p.SyncPos = 960 + .195 * p.SyncTps;
            p.CheckDeadline(10.195, 0, 0);
            Check(!p.Holding && p.Pos > 1440 && p.VisualPos(0) == 960, "grace keeps repeated targets visually distinct");
            p.CheckDeadline(10.25, 0, 10.3);
            Check(!p.Holding && p.VisualPos(.02) == 960, "analysis cannot consume the pending sustain");
            p.CheckDeadline(10.31, 0, 0);
            Check(p.Holding && p.Pos == 960 && p.VisualPos(0) == 960, "hold restores the pending note's full duration");
            p.Pause();
            Check(p.VisualPos(0) == 960, "pause retains the first repeated note");
            p.Play(false);
            p.Release();
            Check(!p.Waiting && p.Ei == 1 && p.CurrentEvent().Tick - p.Pos == 480, "next repeated note is a full interval away after a hold");
        }

        void LearnMotionChecks()
        {
            // Simulate the pitch/chord analysis finishing with the audio clock
            // ahead of the pinned fretboard, including a very short interval.
            foreach (var (bpm, interval, delay) in new[] { (80, 960, .11), (100, 480, .13), (120, 960, .23), (160, 480, .29) })
            {
                var song = SongEdit.NewSong("Motion", bpm, 2);
                var track = song.Tracks[0];
                int start = track.Measures[0].Start;
                foreach (int tick in new[] { start, start + interval })
                    track.Events.Add(new SEvent { Tick = tick, Dur = interval, Notes = new() { new SNote(5, 2, 47) } });
                var p = new SongPlayer { WaitMode = true };
                p.SetSong(song);
                p.SetTrack(track);
                p.Play(false);
                p.Waiting = p.HasSync = true;
                p.SyncTps = bpm * SongModel.TPQ / 60.0;
                p.Pos = p.SyncPos = start + delay * p.SyncTps;
                double before = p.VisualPos(0);
                double clock = p.Pos;
                p.Release();
                double previous = p.VisualPos(0);
                Check(Math.Abs(previous - before) < .001 && p.Pos < start + interval, $"no jump on confirmation at {bpm} bpm");
                if (delay < SongPlayer.LearnWindow)
                    Check(Math.Abs(p.Pos - clock) < .001, $"normal confirmation preserves tempo at {bpm} bpm");
                double release = p.Pos;
                foreach (int fps in new[] { 30, 60, 100, 144 })
                {
                    p.Pos = release;
                    p.Waiting = false;
                    previous = p.LearnPosition();
                    double step = p.SyncTps / fps;
                    bool smooth = true;
                    // The next target must be fully in place by the hold deadline.
                    double deadline = start + interval + p.SyncTps * SongPlayer.LearnWindow;
                    while (p.Pos < deadline)
                    {
                        p.Pos = Math.Min(deadline, p.Pos + step);
                        if (p.Pos >= start + interval) p.Waiting = true;
                        double next = p.LearnPosition();
                        smooth &= next >= previous && next - previous <= 1.4 * step;
                        previous = next;
                    }
                    Check(smooth && previous == start + interval, $"smooth arrival at {bpm} bpm, {fps} fps");
                }

                p.SeekTick(start);
                p.Waiting = p.HasSync = true;
                p.ArmedTime = 10;
                p.CheckDeadline(11, .12, 0);
                p.Release();
                Check(p.VisualPos(.12) == start, "output latency cannot pull a released note backwards");
                p.SeekTick(start + interval);
                Check(p.VisualPos(0) == start + interval, "seek clears release motion");
            }

            // Sparse Learn targets with recorded audio. A correct pluck may be
            // confirmed well after 200 ms once device and analysis delays are included.
            var sparse = SongEdit.NewSong("Recorded exercise", 162, 10);
            sparse.AudioPath = "test.ogg";
            SongEdit.BuildBeatTimes(sparse, 0);
            var rhythm = sparse.Tracks[0];
            foreach (var m in rhythm.Measures)
                rhythm.Events.Add(new SEvent { Tick = m.Start, Dur = 960, Notes = { new SNote(6, 0, 40) } });
            var learn = new SongPlayer { WaitMode = true };
            learn.SetSong(sparse);
            learn.SetTrack(rhythm);
            learn.Play(false);
            learn.SyncTps = 162 * SongModel.TPQ / 60.0;
            double rewind = 0;
            foreach (double delay in new[] { .18, .24, .28, .32, .36, .44 })
            {
                learn.Waiting = learn.HasSync = true;
                learn.ArmedTime = 10;
                learn.Pos = learn.SyncPos = learn.CurrentEvent().Tick + delay * learn.SyncTps;
                double before = sparse.AudioTimeAt(learn.Pos);
                learn.Release();
                rewind += before - sparse.AudioTimeAt(learn.Pos);
            }
            Check(Math.Abs(rewind) < .0001, $"late confirmations do not rewind recorded audio ({rewind * 1000:F0} ms)");
            learn.Waiting = true;
            learn.CheckDeadline(10.32, .08, 0);
            Check(!learn.Holding, "sparse recorded exercise allows a slightly late attack");
            learn.CheckDeadline(10.40, .08, 0);
            Check(learn.Holding && learn.Pos == learn.CurrentEvent().Tick, "missing a note still pauses on its target");

            var loopSong = SongEdit.NewSong("Last note", 120, 2);
            var tr = loopSong.Tracks[0];
            int last = tr.Measures[1].Start - 240;
            tr.Events.Add(new SEvent { Tick = last, Dur = 240, Notes = new() { new SNote(5, 2, 47) } });
            var loop = new SongPlayer { WaitMode = true };
            loop.SetSong(loopSong);
            loop.SetTrack(tr);
            loop.SetLoop(1, 1);
            loop.Play(false);
            loop.Waiting = true;
            loop.Pos = loop.Loop.b;
            loop.SyncTps = 1920;
            loop.Pause();
            loop.Play(false);
            Check(loop.Waiting && loop.VisualPos(0) == last, "pause at the loop boundary retains its pending target");
            loop.Release();
            Check(loop.VisualPos(0) == last && loop.Pos < loop.Loop.b, "loop does not restart on confirmation");
            loop.Pos = loop.Loop.b;
            Check(loop.VisualPos(0) == loop.Loop.b, "last note reaches its end before the loop wraps");
        }

        void VstChecks()
        {
            GD.Print("== vst3");
            Check(VstRack.DefaultPluginName(@"C:\Program Files\Common Files\VST3\Guitar Rig 7.vst3") == "Guitar Rig 7",
                "vst3 default name strips directory and extension");
            Check(VstRack.DefaultPluginName("/usr/lib/vst3/Effect.vst3/") == "Effect" &&
                VstRack.DefaultPluginName("/Library/Audio/Plug-Ins/VST3/Amp.vst3/") == "Amp" &&
                VstRack.DefaultPluginName(@"C:\VST3\Delay.vst3\") == "Delay",
                "vst3 bundle names accept Windows, Linux and macOS separators");
            Check(VstRack.DefaultPluginName("AudioUnit:Apple:AUNewPitch") == "Apple:AUNewPitch",
                "vst3 default name strips AudioUnit prefix");

            var sampleCfgs = new System.Collections.Generic.List<VstSlotConfig>
            {
                new() { Path = @"C:\VST3\Guitar Rig 7.vst3", Name = "Guitar Rig 7", Enabled = true, StateB64 = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }) },
                new() { Path = @"C:\VST3\Delay.vst3", Name = "Delay", Enabled = false, StateB64 = "" },
            };
            var back = VstRack.FromJson(VstRack.ToJson(sampleCfgs));
            Check(back.Count == 2 && back[0].Path == sampleCfgs[0].Path && back[0].Name == "Guitar Rig 7" && back[0].Enabled && back[0].StateB64 == sampleCfgs[0].StateB64 &&
                back[1].Name == "Delay" && !back[1].Enabled && back[1].StateB64 == "",
                "vst3 config json round trip");

            using var rack = new VstRack();
            rack.BypassBaseAmp = true;
            rack.ApplyPresetAsync(VstRack.Preset(false, Array.Empty<VstSlotConfig>())).GetAwaiter().GetResult();
            Check(!rack.BypassBaseAmp && rack.SlotCount == 0, "empty preset resets amp bypass");
            rack.BypassBaseAmp = true;
            rack.ApplyPresetAsync(null).GetAwaiter().GetResult();
            Check(!rack.BypassBaseAmp && rack.SlotCount == 0, "legacy preset restores built-in amp");
            var l = new float[256];
            var r = new float[256];
            for (int i = 0; i < l.Length; i++) l[i] = r[i] = 0.25f;
            Check(!rack.HasActiveSlots && !rack.Process(l, r, l.Length) && l[0] == 0.25f,
                "empty vst3 rack is zero-overhead no-op");

            // AmpDsp with bypassBase=true passes clean DI while still honoring mute ramp & -1 dB limiter.
            var dsp = new AmpDsp();
            dsp.Prepare(48000.0);
            var prm = new System.Collections.Generic.Dictionary<string, double>();
            foreach (var p in AudioEngine.Params) prm[p.key] = p.def;
            dsp.SetParams(prm, false);
            var inL = new float[1024];
            var outL = new float[1024];
            var outR = new float[1024];
            for (int i = 0; i < inL.Length; i++) inL[i] = 0.2f * MathF.Sin((float)(2.0 * Math.PI * 220.0 * i / 48000.0));
            dsp.Process(inL, null, 1, outL, outR, inL.Length, rack, bypassBase: true);
            bool diClean = true;
            for (int i = 256; i < inL.Length; i++)
                if (MathF.Abs(outL[i] - inL[i]) > 1e-4f || MathF.Abs(outR[i] - inL[i]) > 1e-4f) { diClean = false; break; }
            Check(diClean, "amp dsp bypass passes clean DI through to VST chain");

            rack.BypassBaseAmp = true;
            CheckSoftwareMonitor(dsp, rack, 48000);

            for (int i = 0; i < inL.Length; i++) inL[i] = 4.0f;
            dsp.Process(inL, null, 1, outL, outR, inL.Length, rack, bypassBase: true);
            Check(outL.All(v => MathF.Abs(v) <= 0.9501f), "amp dsp bypass still enforces output limiter");

            dsp.SetMuted(true);
            dsp.Process(inL, null, 1, outL, outR, inL.Length, rack, bypassBase: true);
            Check(MathF.Abs(outL[^1]) < 1e-4f, "amp dsp bypass still enforces mute ramp");
        }

        void TuningAdaptChecks()
        {
            GD.Print("== tuning adaptation");
            var std6to1 = new[] { 40, 45, 50, 55, 59, 64 };
            var dropD6to1 = new[] { 38, 45, 50, 55, 59, 64 };

            var cSharpTr = new STrack
            {
                Name = "Rhythm", Tuning = new() { 61, 56, 52, 47, 42, 37 }, Measures = { new SMeasure() },
                Events =
                {
                    new SEvent { Tick = 960, Dur = 480, Notes = { new SNote(6, 14, 51) { SlideTo = 12 } } },
                    new SEvent { Tick = 1440, Dur = 480, Notes = { new SNote(6, 14, 51, NoteKind.Tie) } },
                    new SEvent { Tick = 1920, Dur = 480, Notes = { new SNote(5, 0, 42) } },
                    new SEvent { Tick = 2400, Dur = 480, Chord = "E5", Notes = { new SNote(6, 3, 40), new SNote(5, 5, 47), new SNote(4, 5, 52) } },
                    new SEvent { Tick = 2880, Dur = 480, Chord = "F#5", Notes = { new SNote(6, 5, 42), new SNote(5, 7, 49), new SNote(4, 7, 54) } },
                    new SEvent { Tick = 3360, Dur = 480, Chord = "C#5", Notes = { new SNote(6, 0, 37), new SNote(5, 2, 44), new SNote(4, 2, 49) } },
                    new SEvent { Tick = 3840, Dur = 480, Chord = "C#m", Notes = { new SNote(6, 0, 37), new SNote(5, 2, 44), new SNote(4, 2, 49), new SNote(3, 0, 52), new SNote(2, 0, 56), new SNote(1, 0, 61) } },
                },
                Moves = { (0, 0) }
            };
            var adCSharp = TrackBuilder.AdaptToTuning(cSharpTr, std6to1);
            Check(adCSharp.Tuning.SequenceEqual(Chords.GuitarStd), "C# std -> E std updates tuning to Standard");
            var n0 = adCSharp.Events[0].Notes[0];
            Check(n0.String == 6 && n0.Fret == 11 && n0.Midi == 51 && n0.SlideTo == 9,
                "C# std (6:14 slide->12) remaps to E std (6:11 slide->9) at exact same pitch");
            var n1 = adCSharp.Events[1].Notes[0];
            Check(n1.String == 6 && n1.Fret == 11 && n1.Kind == NoteKind.Tie, "tied note stays on remapped string & fret");
            var n2 = adCSharp.Events[2].Notes[0];
            Check(n2.String == 6 && n2.Fret == 2 && n2.Midi == 42, "C# std open 5th (F#2) remaps to E std (6:2) at exact same pitch");
            var e5 = adCSharp.Events[3].Notes;
            Check(adCSharp.Events[3].Chord == "E5" && e5[0].String == 6 && e5[0].Fret == 0 && e5[0].Midi == 40 &&
                e5[1].String == 5 && e5[1].Fret == 2 && e5[1].Midi == 47 &&
                e5[2].String == 4 && e5[2].Fret == 2 && e5[2].Midi == 52,
                "C# std E5 (3-5-5) remaps to E std open E5 (0-2-2) at exact same pitch");
            var fs5 = adCSharp.Events[4].Notes;
            Check(fs5[0].String == 6 && fs5[0].Fret == 2 && fs5[1].String == 5 && fs5[1].Fret == 4 && fs5[2].String == 4 && fs5[2].Fret == 4,
                "C# std F#5 (5-7-7) remaps to E std F#5 (2-4-4) at exact same pitch");
            var cs5 = adCSharp.Events[5].Notes;
            int cs5Span = cs5.Max(x => x.Fret) - cs5.Min(x => x.Fret);
            Check(cs5.Select(x => x.String).Distinct().Count() == 3 && cs5Span <= 3 &&
                cs5.All(x => adCSharp.Tuning[x.String - 1] + x.Fret == x.Midi) &&
                cs5[0].Midi == 49 && cs5[1].Midi == 56 && cs5[2].Midi == 61,
                "low C#5 below E2 shifts +1 octave into compact playable voicing in original key");
            var csm = adCSharp.Events[6].Notes;
            int csmSpan = csm.Max(x => x.Fret) - csm.Min(x => x.Fret);
            Check(csm.Select(x => x.String).Distinct().Count() == 6 && csmSpan <= 3 &&
                csm.All(x => adCSharp.Tuning[x.String - 1] + x.Fret == x.Midi),
                "6-string low C#m remaps cleanly to playable 6-string barre chord");

            var dropDTr = new STrack
            {
                Name = "Drop D", Tuning = new() { 64, 59, 55, 50, 45, 38 }, Measures = { new SMeasure() },
                Events =
                {
                    new SEvent { Tick = 960, Dur = 480, Notes = { new SNote(6, 2, 40) } },
                    new SEvent { Tick = 1440, Dur = 480, Chord = "D5", Notes = { new SNote(6, 0, 38), new SNote(5, 0, 45), new SNote(4, 0, 50) } },
                },
                Moves = { (0, 0) }
            };
            var adDropD = TrackBuilder.AdaptToTuning(dropDTr, std6to1);
            Check(adDropD.Events[0].Notes[0].String == 6 && adDropD.Events[0].Notes[0].Fret == 0 && adDropD.Events[0].Notes[0].Midi == 40,
                "Drop D (6:2 = E2) remaps to E std open (6:0 = E2)");
            var d5 = adDropD.Events[1].Notes;
            int d5Span = d5.Where(x => x.Fret > 0).DefaultIfEmpty().Max(x => x?.Fret ?? 0) - d5.Where(x => x.Fret > 0).DefaultIfEmpty().Min(x => x?.Fret ?? 0);
            Check(d5.Select(x => x.String).Distinct().Count() == 3 && d5Span <= 3 &&
                d5[0].Midi == 50 && d5[1].Midi == 57 && d5[2].Midi == 62 &&
                d5.All(x => adDropD.Tuning[x.String - 1] + x.Fret == x.Midi),
                "Drop D low D5 remaps +1 octave to playable D5 on E std");

            var stdTr = new STrack
            {
                Name = "Std", Tuning = Chords.GuitarStd.ToList(), Measures = { new SMeasure() },
                Events = { new SEvent { Tick = 960, Dur = 960, Chord = "E5", Notes = { new SNote(6, 0, 40), new SNote(5, 2, 47), new SNote(4, 2, 52) } } },
                Moves = { (0, 0) }
            };
            var adRev = TrackBuilder.AdaptToTuning(stdTr, dropD6to1);
            var revNotes = adRev.Events[0].Notes;
            Check(revNotes[0].String == 6 && revNotes[0].Fret == 2 && revNotes[0].Midi == 40 &&
                revNotes[1].String == 5 && revNotes[1].Fret == 2 && revNotes[1].Midi == 47 &&
                revNotes[2].String == 4 && revNotes[2].Fret == 2 && revNotes[2].Midi == 52,
                "E std open E5 remaps to Drop D (6:2, 5:2, 4:2) at exact same pitch");

            Check(ReferenceEquals(TrackBuilder.AdaptToTuning(stdTr, std6to1), stdTr), "matching tuning returns original track");

            var techniques = new STrack
            {
                Tuning = dropDTr.Tuning, Measures = { new SMeasure() },
                Events =
                {
                    new SEvent { Notes = { new SNote(4, 0, 50) } },
                    new SEvent { Notes = { new SNote(6, 0, 38), new SNote(4, 0, 50, NoteKind.Tie) } },
                    new SEvent { Notes = { new SNote(6, 0, 38), new SNote(5, 0, 45), new SNote(4, 0, 50, NoteKind.Tie) } },
                    new SEvent { Notes = { new SNote(6, 5, 43) { Tech = Tech.Harmonic, Shift = 19 } } },
                    new SEvent { Notes = { new SNote(4, 7, 57) { Tech = Tech.Harmonic, Shift = 12 } } },
                    new SEvent { Notes = { new SNote(6, 0, 38) { Tech = Tech.Slide, SlideTo = 2 } } },
                    new SEvent { Notes = { new SNote(6, 2, 40) { Tech = Tech.Linked } } },
                    new SEvent { Notes = { new SNote(6, 5, 43) { Tech = Tech.Slide, SlideTo = 7 } } },
                    new SEvent { Notes = { new SNote(6, 7, 45) { Tech = Tech.Linked } } },
                    new SEvent { Notes = { new SNote(6, 3, 41) { Tech = Tech.Slide, SlideTo = 20 } } },
                    new SEvent { Notes = { new SNote(6, 20, 58) { Tech = Tech.Linked } } }
                }
            };
            var mapped = TrackBuilder.AdaptToTuning(techniques, std6to1).Events;
            var held = mapped[1].Notes[1];
            Check(held.String == mapped[0].Notes[0].String && held.String != mapped[1].Notes[0].String &&
                held.Midi == 50 && mapped[1].Notes[0].Midi == 50, "adaptation reserves tied strings before new attacks");
            Check(mapped[2].Notes.Select(n => n.String).Distinct().Count() == 3 &&
                mapped[2].Notes[2].String == held.String && mapped[2].Notes.Select(n => n.Midi).SequenceEqual(new[] { 50, 57, 50 }),
                "chord voicing respects held strings");
            var harmonic = mapped[3].Notes[0];
            Check(harmonic.Target == 62 && harmonic.Midi == Chords.GuitarStd[harmonic.String - 1] + harmonic.Fret &&
                (harmonic.Tech.HasFlag(Tech.Harmonic) ? Technique.HarmonicShift(harmonic.Fret) : 0) == harmonic.Shift,
                "moved harmonic has a playable sounding pitch");
            Check(mapped[4].Notes[0].Target == 69 && mapped[4].Notes[0].Tech.HasFlag(Tech.Harmonic),
                "unchanged harmonic stays a harmonic");
            Check(mapped[5].Notes[0].SlideTo == -1 && !mapped[5].Notes[0].Tech.HasFlag(Tech.Slide) &&
                mapped[6].Notes[0].Midi == 40 && !mapped[6].NoPick, "octave boundary removes an impossible slide and its link");
            Check(mapped[7].Notes[0].SlideTo == mapped[8].Notes[0].Fret &&
                mapped[7].Notes[0].String == mapped[8].Notes[0].String && mapped[8].NoPick,
                "playable slide ends at the actual linked note");
            Check(techniques.Events[5].Notes[0].SlideTo == 2 && techniques.Events[6].NoPick,
                "adaptation does not edit the source slide");
            Check(mapped[9].Notes[0].SlideTo == 18 && mapped[10].Notes[0].String == 6 &&
                mapped[10].Notes[0].Fret == 18 && mapped[10].NoPick, "long slide takes priority over an easier hand position");
        }

        void LiveMonitorChecks()
        {
            GD.Print("== live monitor");
            var std = Chords.GuitarStd; // 64, 59, 55, 50, 45, 40 (strings 1..6)

            var (m440, c440) = LiveMonitor.FreqToMidi(440.0);
            Check(m440 == 69 && Math.Abs(c440) < 0.01, "FreqToMidi A440 = MIDI 69");
            double a444 = 440.0 * Math.Pow(2.0, 25.0 / 1200.0);
            var (mDet, cDet) = LiveMonitor.FreqToMidi(a444, 25.0);
            Check(mDet == 69 && Math.Abs(cDet) < 0.05, "FreqToMidi respects detuned recording");

            var t3_7 = new System.Collections.Generic.List<SNote> { new(3, 7, 62) };
            Check(LiveMonitor.TryResolvePosition(62, std, t3_7, 7, 7, 0, 0, out int s, out int f, out bool on)
                && s == 3 && f == 7 && on, "exact target match anchors on (3, 7)");
            Check(LiveMonitor.TryResolvePosition(61, std, t3_7, 7, 7, 0, 0, out s, out f, out on)
                && s == 3 && f == 6 && !on, "1 fret flat stays on target string (3, 6)");
            Check(LiveMonitor.TryResolvePosition(63, std, t3_7, 7, 7, 0, 0, out s, out f, out on)
                && s == 3 && f == 8 && !on, "1 fret sharp stays on target string (3, 8)");
            Check(LiveMonitor.TryResolvePosition(57, std, t3_7, 7, 7, 0, 0, out s, out f, out on)
                && s == 4 && f == 7 && !on, "adjacent string at same fret anchors on (4, 7)");
            Check(LiveMonitor.TryResolvePosition(66, std, t3_7, 7, 7, 0, 0, out s, out f, out on)
                && s == 2 && f == 7 && !on, "adjacent higher string at same fret anchors on (2, 7)");

            var t5_0 = new System.Collections.Generic.List<SNote> { new(5, 0, 45) };
            Check(LiveMonitor.TryResolvePosition(50, std, t5_0, 3, 7, 0, 0, out s, out f, out on)
                && s == 4 && f == 0 && !on, "wrong open string anchors on (4, 0) rather than (5, 5)");

            var tBend = new System.Collections.Generic.List<SNote> { new(3, 7, 62) { Bend = 2.0 } };
            Check(LiveMonitor.TryResolvePosition(63, std, tBend, 7, 7, 0, 0, out s, out f, out on)
                && s == 3 && f == 7, "mid-bend stays anchored on fretted position (3, 7)");
            Check(LiveMonitor.TryResolvePosition(64, std, tBend, 7, 7, 0, 0, out s, out f, out on)
                && s == 3 && f == 7, "full-bend target stays anchored on (3, 7)");

            var capo2 = std.Select(m => m + 2).ToArray();
            var tCapo = new System.Collections.Generic.List<SNote> { new(5, 2, 49) };
            Check(LiveMonitor.TryResolvePosition(49, capo2, tCapo, 3, 7, 0, 0, out s, out f, out on)
                && s == 5 && f == 2 && on, "capo tuning maps fret relative to capo");

            Check(LiveMonitor.TryResolvePosition(57, std, null, 7, 7, 4, 5, out s, out f, out on)
                && s == 4 && f == 7 && !on, "free play prefers previous string in visible window");

            Check(!LiveMonitor.TryResolvePosition(30, std, null, 4, 7, 0, 0, out s, out f, out on),
                "out-of-range low pitch returns false");

            double[] emFreqs = { 82.41, 123.47, 164.81, 196.00, 246.94, 329.63 };
            bool[] e2HarmOnly = { true, false, true, false, true, true };
            Check(!LiveMonitor.IsPolyphonicChord(82.41, emFreqs, e2HarmOnly, out _),
                "single low E harmonics not mistaken for full Em chord");
            bool[] emStrum = { true, true, true, true, true, true };
            Check(LiveMonitor.IsPolyphonicChord(82.41, emFreqs, emStrum, out int matched) && matched == 6,
                "strummed Em recognized as polyphonic chord");
            Check(LiveMonitor.IsPolyphonicChord(0.0, emFreqs, new[] { true, true, false, false, false, false }, out matched) && matched == 2,
                "unpitched YIN with >=2 chord notes recognized as polyphonic");

            Check(LiveMonitor.ComputeFadeAlpha(0.10) == 1f &&
                LiveMonitor.ComputeFadeAlpha(0.30) > 0f && LiveMonitor.ComputeFadeAlpha(0.30) < 1f &&
                LiveMonitor.ComputeFadeAlpha(1.0) == 0f, "live fade hold and decay curve");

            var ana = new Analyzer();
            ana.Start();
            try
            {
                const double sr = 48000.0;
                var tone = new float[4096];
                for (int i = 0; i < tone.Length; i++) tone[i] = (float)(0.25 * Math.Sin(2 * Math.PI * 220.0 * i / sr));
                ana.Submit(new AnalysisJob { Id = "live", Kind = "live", X = tone, YinLength = tone.Length, Fs = sr, Gate = 0.004 });
                AnalysisResult r = null;
                for (int t = 0; t < 100 && r == null; t++) { System.Threading.Thread.Sleep(5); r = ana.Take("live"); }
                Check(r != null && !r.Quiet && Math.Abs(r.F - 220.0) < 2.0 && r.Rms > 0.1,
                    $"analyzer live single note at {sr} Hz (F={r?.F:F1})");

                void CheckLiveChord(double rate, double[] targets, double[] signal, bool chord, string label)
                {
                    int length = 4096 * Dsp.SpectrumDecimation(rate);
                    var samples = System.Buffers.ArrayPool<float>.Shared.Rent(length + 1);
                    // An oversized rented array must never contribute its unused tail.
                    Array.Clear(samples);
                    for (int i = 0; i < length; i++)
                        foreach (double f in signal)
                            samples[i] += (float)(0.05 * Math.Sin(2 * Math.PI * f * i / rate));
                    ana.Submit(new AnalysisJob { Id = "live", Kind = "live", X = samples, Length = length, Pooled = true,
                        YinLength = length / 2, Fs = rate, Gate = 0.004, Freqs = targets.ToList() });
                    AnalysisResult result = null;
                    for (int t = 0; t < 100 && result == null; t++) { System.Threading.Thread.Sleep(5); result = ana.Take("live"); }
                    Check(result?.Heard != null && !result.Quiet && result.Heard.All(b => b) &&
                        LiveMonitor.IsPolyphonicChord(result.F, targets, result.Heard, out _) == chord,
                        $"analyzer live {label} at {rate} Hz (YIN={result?.F:F1})");
                }

                double[] a5 = { 110.0, 164.81, 220.0 };
                double[] harmonics = { 82.41, 164.82, 247.23, 329.64 };
                foreach (double rate in new[] { 44100.0, 48000.0, 96000.0, 192000.0 })
                {
                    CheckLiveChord(rate, emFreqs, emFreqs, true, "Em");
                    CheckLiveChord(rate, a5, a5, true, "A5");
                    CheckLiveChord(rate, a5, new[] { 55.0, 110.0, 165.0, 220.0 }, false, "low A with harmonics");
                    CheckLiveChord(rate, harmonics, harmonics, false, "single E with harmonics");
                }
            }
            finally { ana.Stop(); }
        }

        void PracticeChecks()
        {
            GD.Print("== practice");
            var song = SongEdit.NewSong("Test", 120, 4);
            var tr = song.Tracks[0];
            var p = new SongPlayer();
            p.SetSong(song); p.SetTrack(tr);
            p.SetLoop(3, 1);
            Check(p.Loop.a == tr.Measures[2].Start && p.Loop.b == tr.Measures[3].Start, "reversed range becomes one bar");
            p.Stop(); p.Play();
            var before = p.Pos;
            p.Pause(); p.Play();
            Check(p.Pos == before && p.Pre.Count == 4, "pause during count-in does not move the start");
            p.WaitMode = true; p.Stop(); p.Play();
            Check(p.Pos == p.Loop.a && p.Pre.Count == 0, "restart at loop start in Learn");
            p.Waiting = true; p.Release();
            Check(!p.Waiting && p.Ei == 1, "release advances one target");
            tr.Events.Add(new SEvent { Tick = 960, Dur = 4800 });
            tr.Events.Add(new SEvent { Tick = 1920, Dur = 480 });
            p.ReindexEvents();
            Check(p.FirstStillSounding(4900) == 0 && p.FirstStillSounding(5761) == 2,
                "long sustain remains visible across shorter notes and bar lines");
            var s = new GameSession();
            s.Add(0, "perfect"); s.Retried.Add(1); s.Add(1, "good"); s.Add(2, "miss");
            Check(s.Completed == 2 && s.FirstTry == 1, "distinguish completed, retried and skipped");
            s.NewPass();
            Check(s.Completed == 0 && s.FirstTry == 0 && s.Retried.Count == 0, "loop clears previous attempts");
            for (int i = 0; i < 30; i++) s.Add(i, "perfect");
            Check(s.Score == 6000 && s.LastPopup.Points == 300 && s.Milestone?.Combo == 30 &&
                GameSession.Multiplier(s.Combo) == 4, "combo unlocks the next multiplier after scoring the hit");
            s.Add(30, "perfect", extras: new() { 2 });
            Check(s.LastPopup.Points == 280 && s.Milestone?.Combo == 30, "feedback uses awarded points and keeps the milestone");
            s.Add(30, "miss");
            Check(s.Combo == 31 && s.LastPopup.Points == 280, "duplicate grade does not replace feedback");
            s.Add(31, "wrong");
            Check(s.Combo == 0 && s.LostCombo.Count == 31 && s.Milestone == null && s.MaxCombo == 31,
                "wrong note ends the celebration and reports the lost streak");
            s.Add(32, "ok");
            Check(s.LostCombo.Count == 31, "a fast recovery leaves the streak notice readable");
            s.Add(33, "miss");
            Check(s.LostCombo.Count == 1 && s.Combo == 0, "miss breaks the new streak");
            s.NewPass();
            Check(s.LastPopup == null && s.Milestone == null && s.Fx.Count == 1 && s.Fx[0].Restart,
                "loop clears feedback and pending effects");
            for (int i = 0; i < 5; i++) s.Add(i, "perfect");
            Check(s.Milestone?.Combo == 5, "short streak gets a first celebration");
            s.Retry(5, SongPlayer.NowS());
            Check(s.Combo == 5 && s.Score == 500 && !s.Results.ContainsKey(5) && s.Milestone == null &&
                s.Fx[^1].Grade == "wrong", "learn retries give feedback without scoring a miss");
            Check(GameSession.Ranked(2, false, false, 0, 1) &&
                !GameSession.Ranked(1, false, false, 0, 1) && !GameSession.Ranked(2, true, false, 0, 1) &&
                !GameSession.Ranked(2, false, true, 0, 1) && !GameSession.Ranked(2, false, false, 1, 1) &&
                !GameSession.Ranked(2, false, false, 0, 0.75), "only full original challenges at tempo qualify");
        }

        void TechniqueChecks()
        {
            GD.Print("== techniques");
            string Order(params BarRepeat[] bars) => string.Join("", System.Linq.Enumerable.Select(Repeats.Order(bars), i => (char)('A' + i)));
            var plain = new BarRepeat();
            var open = new BarRepeat { Open = true };
            Check(Order(plain, open, new BarRepeat { Close = 1 }, plain) == "ABCBCD", "repeat played twice");
            Check(Order(open, new BarRepeat { Close = 1, Endings = 1 }, new BarRepeat { Endings = 2 }, plain) == "ABACD", "alternate endings");
            Check(Order(open, new BarRepeat { Close = 1, Endings = 1 }, new BarRepeat { Close = 1, Endings = 2 }, new BarRepeat { Endings = 4 }) == "ABACAD", "three endings");
            Check(Order(new BarRepeat { Close = 1 }, open, new BarRepeat { Close = 1 }) == "AABCBC", "two repeats in a row");

            RawNote N(int s, int f, Tech t = Tech.None) => new(s, f) { Tech = t };
            var first = N(3, 5); first.Hammer = true;
            var second = N(3, 7); second.SlideNext = 2;
            var third = N(3, 9);
            var beats = new System.Collections.Generic.List<RawBeat>
            {
                new() { Tick = 960, Dur = 480, Measure = 1, Notes = new() { first } },
                new() { Tick = 1440, Dur = 480, Measure = 1, Notes = new() { second } },
                new() { Tick = 1920, Dur = 960, Measure = 1, Notes = new() { third } },
            };
            TrackBuilder.LinkPairs(beats);
            Check(second.Tech.HasFlag(Tech.HammerOn) && !first.Tech.HasFlag(Tech.HammerOn), "hammer-on lands on the second note");
            Check(second.SlideTo == 9 && third.Tech.HasFlag(Tech.Linked), "legato slide links the target");

            var capo = new System.Collections.Generic.List<RawBeat> { new() { Tick = 960, Notes = new() { N(1, 0), N(2, 5) } } };
            RsConverter.RelativeToCapo(capo, 2);
            Check(capo[0].Notes[0].Fret == 0 && capo[0].Notes[1].Fret == 3, "capo: frets count from the capo");

            var measures = new System.Collections.Generic.List<SMeasure> { new(1, 960, 3840, 4, 4) };
            var raw = new System.Collections.Generic.List<RawBeat>
            {
                new() { Tick = 960, Dur = 960, Measure = 1, Notes = new() { N(1, 7, Tech.Harmonic | Tech.PalmMute) } },
                new() { Tick = 1920, Dur = 960, Measure = 1, Notes = new() { N(1, 9, Tech.HammerOn) } },
                new() { Tick = 2880, Dur = 960, Measure = 1, Notes = new() { N(1, 9, Tech.Ignore) } },
            };
            var song = new SSong { CentOffset = 25 };
            song.Tracks.Add(TrackBuilder.BuildTrack("t", System.Linq.Enumerable.ToList(Chords.GuitarStd), measures, raw));
            var path = "user://tech_test.rsong";
            SongIO.Save(song, path);
            var (back, _) = SongIO.LoadFile(path);
            DirAccess.RemoveAbsolute(path);
            var ev = back.Tracks[0].Events;
            Check(ev[0].Notes[0].Tech == (Tech.Harmonic | Tech.PalmMute) && back.CentOffset == 25, "techniques survive saving");
            Check(ev[0].Notes[0].Target == ev[0].Notes[0].Midi + 12, "7th fret harmonic sounds an octave up");
            Check(ev[1].NoPick && !ev[0].NoPick, "hammer-on needs no pick");
            Check(!ev[2].Scored && ev[1].Scored, "ignored notes are not scored");
            double a440 = 440 * System.Math.Pow(2, 25 / 1200.0);
            Check(System.Math.Abs(GameJudge.CentsVs(a440, 440, 0, 25)) < 0.01 && System.Math.Abs(GameJudge.CentsVs(440, 440, 0, 25)) < 0.01, "detuned recording accepted");
        }

        void CheckSoftwareMonitor(AmpDsp dsp, VstRack rack, int rate)
        {
            using var generator = new AudioStreamGenerator { MixRate = rate, BufferLength = 0.1f };
            using var playback = (AudioStreamGeneratorPlayback)generator.InstantiatePlayback();
            var frames = new Vector2[1024];
            for (int i = 0; i < frames.Length; i++)
                frames[i] = Vector2.One * (0.25f * MathF.Sin(i * 0.1f));
            int space = playback.GetFramesAvailable();
            using (var monitor = new SoftwareMonitor(dsp, rack, playback))
            {
                monitor.Submit(frames);
                bool delivered = System.Threading.SpinWait.SpinUntil(() => monitor.Read(frames) == frames.Length, 2000);
                Check(delivered && frames.All(f => f.IsFinite()) && frames.Any(f => f.Length() > 0.001f),
                    "software monitor returns finite audio for analysis");
            }
            Check(playback.GetFramesAvailable() == space - frames.Length, "software monitor feeds the Godot playback buffer");
        }

        async System.Threading.Tasks.Task RunVstSmoke(string explicitPath)
        {
            GD.Print("== vst3 smoke");
            Check(VstRack.IsSupported, "native VST host available");
            if (!VstRack.IsSupported) return;
            var found = await VstRack.ScanPluginsAsync();
            GD.Print($"  scanned {found.Count} plugins: {string.Join(", ", found.Take(8).Select(p => $"{p.Name} [{p.Identifier}]"))}");
            string target = !string.IsNullOrWhiteSpace(explicitPath)
                ? explicitPath
                : found.FirstOrDefault(p => !p.IsInstrument)?.Identifier ?? found.FirstOrDefault()?.Identifier ?? "";
            Check(target != "", $"found plugin to test: {target}");
            if (target == "") return;

            using var rack = new VstRack();
            rack.ConfigureAudio(44100.0, 4096);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var info = await rack.AddPluginAsync(target);
            Check(info != null && info.Ready && info.Error == "", $"loaded '{info?.Name}' by '{info?.Vendor}' in {sw.ElapsedMilliseconds} ms (lat={info?.LatencySamples} smp, err='{info?.Error}')");
            if (info == null || !info.Ready) return;
            if (OS.GetCmdlineUserArgs().Contains("--vst-editor"))
            {
                await rack.ToggleEditorAsync(info.Id);
                await ToSignal(GetTree().CreateTimer(0.5), SceneTreeTimer.SignalName.Timeout);
                bool opened = rack.SnapshotInfo()[0].EditorOpen;
                Check(opened, "native editor opened");
                if (opened) await rack.ToggleEditorAsync(info.Id);
                Check(!rack.SnapshotInfo()[0].EditorOpen, "native editor closed");
            }

            var dsp = new AmpDsp();
            dsp.Prepare(44100.0);
            var inL = new float[64];
            var outL = new float[64];
            var outR = new float[64];
            float peak = 0f;
            bool finite = true;
            await System.Threading.Tasks.Task.Run(() =>
            {
                for (int blk = 0; blk < 120; blk++)
                {
                    for (int i = 0; i < inL.Length; i++)
                        inL[i] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 110.0 * (blk * 64 + i) / 44100.0));
                    dsp.Process(inL, null, 1, outL, outR, 64, rack, bypassBase: true);
                    for (int i = 0; i < 64; i++)
                    {
                        if (!float.IsFinite(outL[i]) || !float.IsFinite(outR[i])) finite = false;
                        peak = MathF.Max(peak, MathF.Max(MathF.Abs(outL[i]), MathF.Abs(outR[i])));
                    }
                }
            });
            Check(rack.HasActiveSlots, "plugin remained active during processing");
            Check(finite && peak > 1e-4f && peak <= 0.9501f, $"processed 120x64 blocks cleanly (finite={finite}, peak={peak:F4})");

            var cfgs = await rack.CaptureConfigsAsync();
            Check(cfgs.Count == 1 && !string.IsNullOrEmpty(cfgs[0].StateB64), $"captured plugin state ({cfgs[0].StateB64.Length} base64 chars)");
            await rack.LoadConfigsAsync(cfgs);
            var after = rack.SnapshotInfo();
            Check(after.Count == 1 && after[0].Ready, "reloaded plugin from saved state");
            rack.BypassBaseAmp = true;
            CheckSoftwareMonitor(dsp, rack, 44100);
            await rack.LoadConfigsAsync(cfgs.Concat(cfgs).ToList());
            var slots = rack.SnapshotInfo();
            Check(slots.Count == 2 && slots.All(s => s.Ready), "two plugins ready in the same rack");
            rack.MoveSlot(slots[1].Id, -1);
            rack.SetSlotEnabled(slots[0].Id, false);
            var ordered = rack.SnapshotInfo();
            Check(ordered[0].Id == slots[1].Id && !ordered[1].Enabled && rack.HasActiveSlots,
                "reordering preserves per-slot bypass");
            rack.SetSlotEnabled(slots[0].Id, true);
            var large = new float[8193];
            Array.Fill(large, 0.1f);
            bool processed = await System.Threading.Tasks.Task.Run(() => rack.Process(large, null, large.Length));
            Check(processed && large.All(float.IsFinite) && rack.SnapshotInfo().All(s => s.Enabled),
                "chained plugins handle a block larger than the native buffer");
            var changing = rack.ApplyPresetAsync(VstRack.Preset(true, cfgs.Concat(cfgs)));
            var clear = rack.ApplyPresetAsync(VstRack.Preset(false, Array.Empty<VstSlotConfig>()));
            await System.Threading.Tasks.Task.WhenAll(changing, clear);
            Check(rack.SlotCount == 0 && !rack.HasActiveSlots && !rack.BypassBaseAmp,
                "switching to an empty preset cancels pending plugins and restores the amp");
        }

        public override async void _Ready()
        {
            foreach (var a in OS.GetCmdlineUserArgs())
            {
                if (a.StartsWith("--vst-smoke"))
                {
                    try { await RunVstSmoke(a.Contains('=') ? a[(a.IndexOf('=') + 1)..] : ""); }
                    catch (Exception ex) { Check(false, ex.ToString()); }
                    GetTree().Quit(fails); return;
                }
                if (a.StartsWith("--convert="))
                {
                    var conv = new RsConverter { OutDir = ProjectSettings.GlobalizePath("user://conv_test"), ConvertAudio = a.Contains("--audio") };
                    conv.Report = (f, t) => { };
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    string err = conv.Convert(a.Substring(10).Split(' ')[0]);
                    GD.Print($"convert -> '{err}' in {sw.ElapsedMilliseconds} ms · {conv.Title} / {conv.Artist} · warnings: {string.Join(" | ", conv.Warnings)}");
                    if (err == "")
                    {
                        var (song, e2) = SongLoader.Load(conv.OutFile);
                        GD.Print($"loaded: {song?.Title} · tempos {song?.Tempos.Count} · beats {song?.BeatTimes.Length} · audio='{song?.AudioPath}' cover='{song?.CoverPath}'");
                        foreach (var t in song.Tracks) GD.Print($"  track {t.Name}: {t.Events.Count} events, {t.Measures.Count} bars, tuning {string.Join(",", t.Tuning)}");
                    }
                    GetTree().Quit(); return;
                }
            }
            if (OS.GetEnvironment("GPG_TEST") == "1" && OS.GetCmdlineUserArgs().Contains("--trash-test"))
            {
                string dir = System.IO.Directory.CreateTempSubdirectory("gpg-trash-test-").FullName;
                string file = dir.PathJoin("practice.rsong");
                string[] neighbors = { dir.PathJoin("second.rsong"), dir.PathJoin("notes.txt"), file + ".bak" };
                foreach (string path in neighbors.Append(file)) System.IO.File.WriteAllText(path, "fixture");
                Check(LibraryView.TrashSong(neighbors[1]) == Error.InvalidParameter, "reject non-song files");
                var result = LibraryView.TrashSong(file);
                Check(neighbors.All(p => System.IO.File.ReadAllText(p) == "fixture"), "shared folder intact");
                Check(result == Error.Ok ? !System.IO.File.Exists(file) : System.IO.File.Exists(file), $"trash or preserve on failure ({result})");
                foreach (string path in neighbors.Append(file)) System.IO.File.Delete(path);
                System.IO.Directory.Delete(dir);
                GetTree().Quit(fails); return;
            }
            const string captures = """
                [{"index":11,"source":4,"properties":{"application.process.id":"123"}},
                 {"index":12,"source":5,"properties":{"application.process.id":"456"}}]
                """;
            Check(PulseInput.FindCapture(captures, 456) == (12u,5u), "identify our capture by process ID");
            Check(PulseInput.FindCapture(captures, 789) == null, "never redirect another client's input");
            EditorChecks();
            LibraryChecks();
            RocksmithChecks();
            TechniqueChecks();
            SongFolderChecks();
            TuningChecks();
            NavChecks();
            TuningAdaptChecks();
            AsioChecks();
            JackChecks();
            CoreAudioChecks(Check);
            VstChecks();
            LiveMonitorChecks();
            AttackChecks();
            RepeatedTargetChecks();
            LearnMotionChecks();
            PracticeChecks();
            var exercise = SongLoader.Load("res://songs/02_basic_chords.gp5").song;
            var stats = SongStats.Compute(exercise);
            var cached = SongStats.FromJson(System.Text.Json.Nodes.JsonNode.Parse(stats.ToJson().ToJsonString()).AsObject());
            Check(cached != null && cached.Tracks[0].Tuning.SequenceEqual(stats.Tracks[0].Tuning) &&
                cached.Tracks[0].Shapes.Count == 3 && cached.Tracks[0].Shapes.Select(ChordUtil.ShapeKey)
                    .SequenceEqual(stats.Tracks[0].Shapes.Select(ChordUtil.ShapeKey)), "catalog preserves chord diagrams and tuning");
            Check(cached != null && cached.Tracks[0].FretMask == stats.Tracks[0].FretMask &&
                cached.Tracks[0].ChordNames.SetEquals(stats.Tracks[0].ChordNames), "cache keeps frets and chord filter data");
            GD.Print("== songs");
            var titles = new System.Collections.Generic.Dictionary<string, string>
            {
                ["00_open_strings.gp5"] = "Open Strings",
                ["01_ode_to_joy.gp5"] = "Ode to Joy (Easy, Two Strings)",
                ["02_basic_chords.gp5"] = "Basic Chords (Em, Am, D, G)",
                ["03_easy_road_basic_chords.gp5"] = "Easy Road (Basic Chords)"
            };
            foreach (var f in DirAccess.GetFilesAt("res://songs"))
            {
                var (song, err) = SongLoader.Load("res://songs/" + f);
                Check(song != null && song.Tracks.Count > 0, $"{f}: {(song != null ? $"{song.Title} · {song.Tracks.Count} tracks · {song.Tracks[0].Events.Count} events · {song.Tracks[0].Measures.Count} bars · bpm {song.BpmAt(1000)}" : err)}");
                if (song != null)
                {
                    var t = song.Tracks[0];
                    if (titles.Remove(f, out var title))
                    {
                        Check(song.Title == title, "English lesson title");
                        if (f.StartsWith("03_"))
                        {
                            Check(song.Tracks.Select(tr => tr.Name).SequenceEqual(new[] { "Chords (Strumming)", "Melody (Single Notes)" }), "English track names");
                            Check(t.Measures.Where(m => m.Marker != "").Select(m => m.Marker).SequenceEqual(
                                new[] { "Intro", "Verse 1", "Chorus", "Bridge", "Verse 2", "Final Chorus", "Outro" }), "English section names");
                        }
                        else Check(t.Name == "Guitar", "English guitar track");
                    }
                    Check(t.Events.All(e => e.Notes.Count > 0 && e.Notes.All(n => n.String >= 1 && n.String <= t.Tuning.Count)), "notes sane");
                    int chords = t.Events.Count(e => e.Chord != "");
                    GD.Print($"       chords named: {chords}, first: {string.Join(" ", t.Events.Take(6).Select(e => e.Chord + ":" + string.Join("/", e.Playable().Select(n => n.String + "-" + n.Fret))))}");
                    var rt = SongIO.ToDict(song).ToJsonString();
                    using (var fa = Godot.FileAccess.Open("user://rt.rsong", Godot.FileAccess.ModeFlags.Write)) fa.StoreString(rt);
                    var (s2, e2) = SongIO.LoadFile("user://rt.rsong");
                    Check(s2 != null && s2.Tracks[0].Events.Count == t.Events.Count, "rsong round trip");
                }
            }
            Check(titles.Count == 0, "all four bundled lessons are available");
            GD.Print("== dsp");
            // E6 at fret 24 must not be mistaken for E5 at fret 12, or vice versa.
            foreach (int rate in new[] { 44100, 48000, 88200, 96000, 176400, 192000 })
            {
                var samples = new float[2048 * Dsp.SpectrumDecimation(rate)];
                foreach (int midi in new[] { 76, 86, 87, 88 })
                {
                    double hz = Chords.MidiFreq(midi);
                    for (int i = 0; i < samples.Length; i++)
                    {
                        double phase = 2 * Math.PI * hz * i / rate;
                        samples[i] = (float)(0.2 * Math.Sin(phase) + 0.07 * Math.Sin(2 * phase));
                    }
                    double found = Dsp.Yin(samples, rate);
                    Check(Math.Abs(1200 * Math.Log2(found / hz)) < 6,
                        $"yin {Chords.MidiName(midi)} at {rate} Hz -> {found:F2} Hz");
                }
            }
            double fs = 48000;
            foreach (double f0 in new[] { 82.41, 110.0, 196.0, 329.63 })
            {
                var x = new float[4096];
                for (int i = 0; i < x.Length; i++) x[i] = (float)(0.3 * Math.Sin(2 * Math.PI * f0 * i / fs) + 0.1 * Math.Sin(4 * Math.PI * f0 * i / fs));
                double est = Dsp.Yin(x, fs);
                Check(Math.Abs(est / f0 - 1) < 0.01, $"yin {f0} Hz -> {est:F2}");
            }
            var chord = new float[8192];
            var notes = new[] { 82.41, 123.47, 164.81, 207.65, 246.94, 329.63 };   // E major
            foreach (var n in notes) for (int i = 0; i < chord.Length; i++) chord[i] += (float)(0.08 * Math.Sin(2 * Math.PI * n * i / fs));
            var sp = Dsp.ComputeSpectrum(chord, fs);
            Check(Dsp.NotesHeard(sp, notes), "chord notes heard");
            Check(!Dsp.NotesHeard(sp, new[] { 466.16 }), "absent note not heard");
            double fs96 = 96000;
            foreach (double f0 in new[] { 82.41, 110.0, 329.63 })
            {
                var x = new float[8192];
                for (int i = 0; i < x.Length; i++) x[i] = (float)(0.3 * Math.Sin(2 * Math.PI * f0 * i / fs96) + 0.1 * Math.Sin(4 * Math.PI * f0 * i / fs96));
                double est = Dsp.Yin(x, fs96);
                Check(Math.Abs(est / f0 - 1) < 0.01, $"yin 96kHz {f0} Hz -> {est:F2}");
            }
            var chord96 = new float[16384];
            foreach (var n in notes) for (int i = 0; i < chord96.Length; i++) chord96[i] += (float)(0.008 * Math.Sin(2 * Math.PI * n * i / fs96));
            var sp96 = Dsp.ComputeSpectrum(chord96, fs96);
            Check(Math.Abs(sp96.Df - 5.86) < 0.05 && Dsp.NotesHeard(sp96, notes), $"quiet E chord heard at 96kHz (df={sp96.Df:F2})");
            Check(!Dsp.NotesHeard(sp96, new[] { 466.16 }), "absent note not heard at 96kHz");

            var weakRoot = new float[16384];
            for (int i = 0; i < weakRoot.Length; i++)
            {
                double t = i / fs96;
                weakRoot[i] += (float)(0.00028 * Math.Sin(2 * Math.PI * 82.41 * t)
                    + 0.004 * Math.Sin(2 * Math.PI * 164.82 * t)
                    + 0.003 * Math.Sin(2 * Math.PI * 247.23 * t));
                foreach (var n in notes.Skip(1)) weakRoot[i] += (float)(0.008 * Math.Sin(2 * Math.PI * n * t));
            }
            Check(Dsp.NotesHeard(Dsp.ComputeSpectrum(weakRoot, fs96), notes), "weak-fundamental low E2 chord accepted via harmonics");

            var missingRoot = new float[16384];
            for (int i = 0; i < missingRoot.Length; i++)
            {
                double t = i / fs96;
                foreach (var n in notes.Skip(1)) missingRoot[i] += (float)(0.008 * Math.Sin(2 * Math.PI * n * t));
            }
            Check(!Dsp.NotesHeard(Dsp.ComputeSpectrum(missingRoot, fs96), notes), "missing-root chord still rejected");
            foreach (double sr in new[] { 88200.0, 176400.0, 192000.0 })
            {
                int mult = Math.Max(1, Dsp.SpectrumDecimation(sr) / 2);
                var yx = new float[4096 * mult];
                for (int i = 0; i < yx.Length; i++) yx[i] = (float)(0.3 * Math.Sin(2 * Math.PI * 110.0 * i / sr) + 0.1 * Math.Sin(4 * Math.PI * 110.0 * i / sr));
                double est = Dsp.Yin(yx, sr);
                Check(Math.Abs(est / 110.0 - 1) < 0.01, $"yin {sr} Hz 110 Hz -> {est:F2}");

                var cx = new float[8192 * mult];
                foreach (var n in notes) for (int i = 0; i < cx.Length; i++) cx[i] += (float)(0.008 * Math.Sin(2 * Math.PI * n * i / sr));
                var csp = Dsp.ComputeSpectrum(cx, sr);
                Check(csp.Df >= 5.3 && csp.Df <= 5.9 && Dsp.NotesHeard(csp, notes), $"chord heard at {sr} Hz (df={csp.Df:F2})");
            }

            // Realistic rich 6-string guitar chord (harmonics 1..5, +-28c fretting detune, background noise).
            var rnd = new Random(42);
            float[] MakeChord(double[] targetFreqs, double sr, double detuneCents = 0)
            {
                var buf = new float[8192];
                for (int i = 0; i < buf.Length; i++)
                {
                    double t = i / sr;
                    double v = 0.0005 * (rnd.NextDouble() * 2 - 1);
                    for (int s = 0; s < targetFreqs.Length; s++)
                    {
                        double sign = s % 2 == 0 ? 1.0 : -1.0;
                        double f = targetFreqs[s] * Math.Pow(2.0, sign * detuneCents / 1200.0);
                        for (int h = 1; h <= 5; h++)
                            v += (0.015 / h) * Math.Sin(2 * Math.PI * f * h * t);
                    }
                    buf[i] = (float)v;
                }
                return buf;
            }
            double[] gMaj = { 98.00, 123.47, 146.83, 196.00, 246.94, 392.00 };
            double[] eMin = { 82.41, 123.47, 164.81, 196.00, 246.94, 329.63 };
            double[] eMaj = { 82.41, 123.47, 164.81, 207.65, 246.94, 329.63 };
            double[] aMin = { 110.00, 164.81, 220.00, 261.63, 329.63 };
            double[] dMaj = { 146.83, 220.00, 293.66, 369.99 };
            Check(Dsp.NotesHeard(Dsp.ComputeSpectrum(MakeChord(gMaj, 48000, 28), 48000), gMaj), "rich detuned G chord accepted");
            Check(!Dsp.NotesHeard(Dsp.ComputeSpectrum(MakeChord(eMin, 48000), 48000), eMaj), "Em rejected against E major");
            Check(!Dsp.NotesHeard(Dsp.ComputeSpectrum(MakeChord(aMin, 48000), 48000), eMin), "Am rejected against Em");
            Check(!Dsp.NotesHeard(Dsp.ComputeSpectrum(MakeChord(gMaj, 48000), 48000), dMaj), "G rejected against D major");

            // Verify ThreadStatic scratch reuse produces identical results across lengths and never bleeds into silence.
            var yin96 = new float[16384];
            for (int i = 0; i < yin96.Length; i++) yin96[i] = (float)(0.3 * Math.Sin(2 * Math.PI * 110.0 * i / 96000.0));
            var yin48 = new float[4096];
            for (int i = 0; i < yin48.Length; i++) yin48[i] = (float)(0.3 * Math.Sin(2 * Math.PI * 329.63 * i / 48000.0));
            var silence48 = new float[4096];
            double y96a = Dsp.Yin(yin96, 96000.0);
            double y48a = Dsp.Yin(yin48, 48000.0);
            double ySil = Dsp.Yin(silence48, 48000.0);
            double y96b = Dsp.Yin(yin96, 96000.0);
            double y48b = Dsp.Yin(yin48, 48000.0);
            Check(Math.Abs(y96a - y96b) < 1e-6 && Math.Abs(y48a - y48b) < 1e-6 && ySil == 0.0 &&
                Math.Abs(y96a / 110.0 - 1.0) < 0.01 && Math.Abs(y48a / 329.63 - 1.0) < 0.01, "dsp yin scratch reuse clean across sizes and silence");

            float[] magReuse = null;
            var spReuse96 = Dsp.ComputeSpectrumInto(chord96.AsSpan(), 96000.0, ref magReuse);
            bool sp96Ok = Dsp.NotesHeard(spReuse96, notes);
            var spReuse48 = Dsp.ComputeSpectrumInto(chord.AsSpan(), 48000.0, ref magReuse);
            bool sp48Ok = Dsp.NotesHeard(spReuse48, notes);
            var spReuseSil = Dsp.ComputeSpectrumInto(new float[8192].AsSpan(), 48000.0, ref magReuse);
            bool spSilOk = !Dsp.NotesHeard(spReuseSil, notes) && spReuseSil.Mag.All(v => v < 1e-7f);
            var spReuse96b = Dsp.ComputeSpectrumInto(chord96.AsSpan(), 96000.0, ref magReuse);
            Check(sp96Ok && sp48Ok && spSilOk && Dsp.NotesHeard(spReuse96b, notes) &&
                Math.Abs(spReuse96b.Df - spReuse96.Df) < 1e-6, "dsp spectrum scratch reuse clean across sizes and silence");

            var snapEng = new AudioEngine();
            try
            {
                var chunk = new Vector2[5000];
                for (int i = 0; i < chunk.Length; i++) { float v = (i % 1000) * 0.001f; chunk[i] = new Vector2(v, v); }
                snapEng.PushInput(chunk);
                var preRef = snapEng.Snapshot("in", 4096);
                var preCopy = new float[4096];
                int preGot = snapEng.CopySnapshot("in", preCopy, 4096);
                Check(preGot == 4096 && preCopy.SequenceEqual(preRef), "audio CopySnapshot matches Snapshot before wrap");

                for (int k = 0; k < 7; k++)
                {
                    for (int i = 0; i < chunk.Length; i++) { float v = ((k * 5000 + i) % 1000) * 0.001f; chunk[i] = new Vector2(v, v); }
                    snapEng.PushInput(chunk);
                }
                var postRef = snapEng.Snapshot("in", 8192);
                var postCopy = new float[8192];
                int postGot = snapEng.CopySnapshot("in", postCopy, 8192);
                Check(postGot == 8192 && postCopy.SequenceEqual(postRef), "audio CopySnapshot matches Snapshot after wrap");
            }
            finally { snapEng.Free(); }
            GD.Print("== misc");
            Check(I18n.Sprintf("%d pts · %+.0f ms · %s · 100%%", 42, -3.4, "x") == "42 pts · -3 ms · x · 100%", "sprintf");
            Check(Chords.IdentifyChord(new() { 40, 47, 52, 56, 59, 64 }) == "E", "identify E");
            Check(GameSession.StarsFor(93) == 3 && GameSession.TierTiming(50) == "perfect", "session tiers");
            GD.Print(fails == 0 ? "ALL OK" : $"{fails} FAILED");
            GetTree().Quit(fails == 0 ? 0 : 1);
        }
    }
}

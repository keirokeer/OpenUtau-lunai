using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public class SineGenerator : ISampleProvider {
        public WaveFormat WaveFormat => waveFormat;
        private WaveFormat waveFormat;

        private readonly double attackSampleCount;
        private readonly double releaseSampleCount;
        private int startSampleOffset;

        public double freq { get; set; }

        private int position;
        private int releasePosition = 0;
        private float gain = 1;

        public bool isActive { get; private set; } = true;
        public bool isPlaying { get; private set; } = true;

        public SineGenerator(double freq, float gain, int attackMs = 25, int releaseMs = 25) {
            waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
            this.freq = freq;
            this.gain = gain;
            position = 0;

            // Number of samples the attack & release fades take
            attackSampleCount = (attackMs / 1000.0f) * waveFormat.SampleRate;
            releaseSampleCount = (releaseMs / 1000.0f) * waveFormat.SampleRate;
        }

        public SineGenerator(double freq, float gain, int attackMs, int releaseMs, int startSampleOffset)
            : this(freq, gain, attackMs, releaseMs) {
            this.startSampleOffset = Math.Max(0, startSampleOffset);
        }

        public void SetGain(float gain) {
            this.gain = gain;
        }

        public int Read(float[] buffer, int offset, int count) {
            // Duplicate sample across two channels
            for (int i = 0; i < count / 2; i++) {
                float sample = i < startSampleOffset ? 0 : GetNextSample();
                buffer[offset + (i * 2)] += (float)sample * gain;
                buffer[offset + (i * 2) + 1] += (float)sample * gain;
            }
            startSampleOffset = Math.Max(0, startSampleOffset - count / 2);
            return count;
        }

        private float GetNextSample() {
            double delta = 2 * Math.PI * freq / waveFormat.SampleRate;
            double sample = Math.Sin(position * delta);

            // Calculate attack envelope
            sample *= Math.Clamp(position / attackSampleCount, 0, 1);

            // Calculate release envelope
            double releaseEnvelope = 1;
            if (!isActive) {
                releaseEnvelope = Math.Clamp(1.0f - ((position - releasePosition) / releaseSampleCount), 0, 1);
            }
            sample *= releaseEnvelope;

            if (releaseEnvelope < double.Epsilon) {
                // Stop sampling this generator if release is completed
                // Instance will be cleaned up later
                isPlaying = false;
            }

            position++;
            return (float)sample * gain;
        }

        public void Stop() {
            if (!isActive) return;

            isActive = false;
            releasePosition = position;
        }
    }

    public class ToneGenerator : ISignalSource {
        private Dictionary<double, SineGenerator> activeFrequencies = new Dictionary<double, SineGenerator>();
        private List<SineGenerator> inactiveFrequencies = new List<SineGenerator>();
        private float gain = 0.4f;

        private readonly object _lockObj = new object();

        public ToneGenerator() {}

        public ToneGenerator(float gain) {
            this.gain = gain;
        }

        public void SetGain(float gain) {
            this.gain = gain;
            lock (_lockObj) {
                foreach (var generator in activeFrequencies.Values) {
                    generator.SetGain(gain);
                }
                foreach (var generator in inactiveFrequencies) {
                    generator.SetGain(gain);
                }
            }
        }

        public bool IsReady(int position, int count) {
            return true;
        }

        public int Mix(int position, float[] buffer, int offset, int count) {
            lock (_lockObj) {
                foreach (var freqEntry in activeFrequencies) {
                    if (freqEntry.Value.isPlaying) {
                        freqEntry.Value.Read(buffer, offset, count);
                    }
                }
                foreach (var generator in inactiveFrequencies) {
                    if (generator.isPlaying) {
                        generator.Read(buffer, offset, count);
                    }
                }
            }

            return position + count;
        }
        public void StartTone(double freq) {
            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    if (activeFrequencies[freq].isActive) {
                        // Don't cut off tone to replace with the same frequency
                        // Should never happen
                        return;
                    }
                }
                activeFrequencies[freq] = new SineGenerator(freq, gain);
            }
        }

        public void StartTone(double freq, int attackMs, int releaseMs, int startSampleOffset) {
            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    if (activeFrequencies[freq].isActive) {
                        return;
                    }
                }
                activeFrequencies[freq] = new SineGenerator(freq, gain, attackMs, releaseMs, startSampleOffset);
            }
        }

        public void StartTones(int startSampleOffset, params (double freq, int attackMs, int releaseMs)[] tones) {
            foreach (var tone in tones) {
                StartTone(tone.freq, tone.attackMs, tone.releaseMs, startSampleOffset);
            }
        }

        public void EndTones(params double[] freqs) {
            foreach (var freq in freqs) {
                EndTone(freq);
            }
        }

        public void EndTone(double freq) {

            lock (_lockObj) {
                if (activeFrequencies.ContainsKey(freq)) {
                    activeFrequencies[freq].Stop();
                    // Move to inactive frequencies list
                    inactiveFrequencies.Add(activeFrequencies[freq]);
                    activeFrequencies.Remove(freq);
                }
            }
            CleanupTones();
        }

        public void EndAllTones() {
            lock (_lockObj) {
                foreach (var tone in activeFrequencies.Values) {
                    tone.Stop();
                    inactiveFrequencies.Add(tone);
                }
                activeFrequencies.Clear();
            }

            CleanupTones();
        }

        private void CleanupTones() {
            lock (_lockObj) {
                inactiveFrequencies.RemoveAll(gen => !gen.isPlaying);
            }
        }
    }

    class PlaybackMix : ISignalSource {
        private readonly ISignalSource masterSource;
        private readonly ISignalSource overlaySource;

        public PlaybackMix(ISignalSource masterSource, ISignalSource overlaySource) {
            this.masterSource = masterSource;
            this.overlaySource = overlaySource;
        }

        public bool IsReady(int position, int count) {
            return masterSource.IsReady(position, count) && overlaySource.IsReady(position, count);
        }

        public int Mix(int position, float[] buffer, int offset, int count) {
            int masterPos = masterSource.Mix(position, buffer, offset, count);
            overlaySource.Mix(position, buffer, offset, count);
            return masterPos;
        }
    }

    public class PlaybackManager : SingletonBase<PlaybackManager>, ICmdSubscriber {
        private PlaybackManager() {
            DocManager.Inst.AddSubscriber(this);
            try {
                Directory.CreateDirectory(PathManager.Inst.CachePath);
                RenderEngine.ReleaseSourceTemp();
            } catch (Exception e) {
                Log.Error(e, "Failed to release source temp.");
            }

            toneGenerator = new ToneGenerator();
            metronomeEngine = new MetronomeEngine();
            editingMix = new MasterAdapter(toneGenerator);
        }

        public readonly ToneGenerator toneGenerator;
        private readonly MetronomeEngine metronomeEngine;
        List<Fader> faders;
        MasterAdapter masterMix;
        MasterAdapter editingMix;

        /// <summary>
        /// The frozen-slot transport: phrase pcm cache (document lifetime) and the
        /// active playback session's per-track slot sources. See MixPlanner.
        /// </summary>
        public MixPlanner MixPlanner { get; } = new MixPlanner();

        double startMs;
        int playbackStartTick;
        /// <summary>
        /// While the master mix is holding for unready audio, freeze the playhead
        /// clock so GetPosition/Waited races cannot jitter it forward/back.
        /// </summary>
        double? playheadHoldMs;
        public int StartTick => DocManager.Inst.Project.timeAxis.MsPosToTickPos(startMs);
        /// <summary>Tick where the current playback session started (for lock start time on pause).</summary>
        public int PlaybackStartTick => playbackStartTick;
        // Playback and pre-render share one lane: both publish into MixPlanner, so a
        // newer pass simply takes over from the older one. Export renders into its own
        // planner and keeps its own lane.
        CancellationTokenSource renderCancellation;
        CancellationTokenSource exportCancellation;
        bool pausedWithMix;
        int playbackRenderGeneration;
        bool playbackMixDirty;
        UVoicePart preRenderFocusPart;
        int preRenderFocusTick = -1;

        // Interactive ONNX edits share the render lane's session (and DirectML) lock, so a
        // pre-render pass in flight makes them wait one audio phrase render per phrase.
        readonly object preRenderGate = new object();
        int preRenderHolders;
        bool preRenderDeferred;
        /// <summary>
        /// Forced passes (Shift+R acoustic retake, render-preset apply) must not be
        /// dropped by per-engine background pre-render prefs.
        /// </summary>
        bool preRenderBypassEngineFilter;
        int preRenderDebounceGen;

        // Loop playback state
        private int loopStartTick = 0;
        private int loopEndTick = -1;

        public Audio.IAudioOutput AudioOutput { get; set; } = new Audio.DummyAudioOutput();
        public bool OutputActive => AudioOutput.PlaybackState == PlaybackState.Playing;
        public bool StartingToPlay { get; private set; }
        public bool PlayingMaster { get; private set; }
        public bool MetronomeEnabled { get; private set; }

        public void PlayTestSound() {
            masterMix = null;
            PlayingMaster = false;
            AudioOutput.Stop();
            AudioOutput.Init(new SignalGenerator(44100, 1).Take(TimeSpan.FromSeconds(1)));
            AudioOutput.Play();
        }

        public void PlayMetronomeClick() {
            masterMix = null;
            PlayingMaster = false;
            toneGenerator.EndAllTones();
            AudioOutput.Stop();
            AudioOutput.Init(new MixingSampleProvider(new[] {
                CreateMetronomePreviewTone(Preferences.Default.MetronomeHighFrequency, TimeSpan.Zero),
                CreateMetronomePreviewTone(Preferences.Default.MetronomeLowFrequency, TimeSpan.FromMilliseconds(300)),
            }) {
                ReadFully = true,
            });
            AudioOutput.Play();
        }

        private static ISampleProvider CreateMetronomePreviewTone(double frequency, TimeSpan delay) {
            return new OffsetSampleProvider(new SineGenerator(frequency, GetMetronomePreviewGain(), 5, 80)) {
                DelayBy = delay,
                Take = TimeSpan.FromMilliseconds(120),
            };
        }

        private static float GetMetronomePreviewGain() {
            return MathF.Sqrt(Math.Clamp(Preferences.Default.MetronomeVolume / 100f, 0f, 1f));
        }

        public static float GetMetronomeGain() {
            return GetMetronomePreviewGain();
        }

        public void PlayTone(double freq) {
            toneGenerator.StartTone(freq);

            // If nothing is playing, start editing mix
            if (!OutputActive) {
                AudioOutput.Stop();
                AudioOutput.Init(editingMix);
                AudioOutput.Play();
            }
        }

        public void EndTone(double freq) {
            toneGenerator.EndTone(freq);
        }

        public void EndAllTones() {
            toneGenerator.EndAllTones();
        }

        public void PlayFile(string file) {
            masterMix = null;
            if (AudioOutput.PlaybackState == PlaybackState.Playing) {
                AudioOutput.Stop();
            }
            try{
                var playSound = Wave.OpenFile(file);
                AudioOutput.Init(playSound.ToSampleProvider());
            } catch (Exception ex) {
                Log.Error(ex, $"Failed to load sample {file}.");
                return;
            }
            AudioOutput.Play();
        } 

        public void PlayOrPause(int tick = -1, int endTick = -1, int trackNo = -1) {
            if (PlayingMaster) {
                PausePlayback();
            } else {
                int rangeStart = DocManager.Inst.rangeStartTick;
                int rangeEnd = DocManager.Inst.rangeEndTick;
                if (rangeEnd > rangeStart) {
                    int playPos = DocManager.Inst.playPosTick;
                    loopStartTick = rangeStart;
                    loopEndTick = rangeEnd;
                    Play(
                        DocManager.Inst.Project,
                        tick: tick == -1 ? ((playPos >= rangeStart && playPos < rangeEnd) ? playPos : rangeStart) : tick,
                        endTick: endTick == -1 ? rangeEnd : endTick,
                        trackNo: trackNo);
                } else {
                    loopEndTick = -1;
                    Play(
                        DocManager.Inst.Project,
                        tick: tick == -1 ? DocManager.Inst.playPosTick : tick,
                        endTick: endTick,
                        trackNo: trackNo);
                }
            }
        }

        public void Play(UProject project, int tick, int endTick = -1, int trackNo = -1) {
            bool forceFreshRender = Preferences.Default.ExperimentalInvalidatePlaybackOnEdit && playbackMixDirty;
            if (!forceFreshRender && pausedWithMix && masterMix != null) {
                var timeAxis = project.timeAxis;
                startMs = timeAxis.TickPosToMsPos(tick);
                // Keep playbackStartTick: warm resume is the same play session
                // (LockStartTime 1/2 must still jump back to where Play began).
                masterMix.SetPosition((int)(startMs * 44100 / 1000) * 2);
                pausedWithMix = false;
                PlayingMaster = true;
                StartingToPlay = false;
                metronomeEngine.StartPlayback(timeAxis, tick);
                AudioOutput.Stop();
                AudioOutput.Init(masterMix);
                AudioOutput.Play();
                // No pre-render here: the pass deferred during the pause must not replace the
                // session this resume is reading from. It runs when playback stops.
                return;
            }
            if (!forceFreshRender && AudioOutput.PlaybackState == PlaybackState.Paused) {
                var timeAxis = project.timeAxis;
                startMs = timeAxis.TickPosToMsPos(tick);
                // Seek the paused mix to the requested tick — required when
                // LockStartTime moved the playhead back while audio stayed paused.
                if (masterMix != null) {
                    masterMix.SetPosition((int)(startMs * 44100 / 1000) * 2);
                }
                PlayingMaster = true;
                metronomeEngine.StartPlayback(timeAxis, tick);
                AudioOutput.Play();
                return;
            }
            if (forceFreshRender) {
                pausedWithMix = false;
                masterMix = null;
            }
            AudioOutput.Stop();
            playbackMixDirty = false;
            Render(project, tick, endTick, trackNo);
            StartingToPlay = true;
            PlayingMaster = true;
        }

        public void StopPlayback() {
            pausedWithMix = false;
            AudioOutput.Stop();
            masterMix = null;
            PlayingMaster = false;
            metronomeEngine.Stop();
            loopEndTick = -1;
            playheadHoldMs = null;
            PhraseWaveformCache.FlushDeferredUi();
            WaveformRefresh.Flush();
            // A pass deferred while playback was paused has nothing to protect any more.
            RunDeferredPreRender();
        }

        public void PausePlayback() {
            if (Preferences.Default.UseSystemDefaultAudioDevice && masterMix != null) {
                var timeAxis = DocManager.Inst.Project.timeAxis;
                int tick = DocManager.Inst.playPosTick;
                startMs = timeAxis.TickPosToMsPos(tick);
                masterMix.SetPosition((int)(startMs * 44100 / 1000) * 2);
                AudioOutput.Stop();
                pausedWithMix = true;
            } else {
                AudioOutput.Pause();
            }
            PlayingMaster = false;
            metronomeEngine.Stop();
            loopEndTick = -1;
            PhraseWaveformCache.FlushDeferredUi();
            WaveformRefresh.Flush();
            // "Do nothing": the pause position becomes the next session start.
            // LockStartTime 1/2 keep the original playbackStartTick for jump-back.
            if (Preferences.Default.LockStartTime == 0) {
                playbackStartTick = DocManager.Inst.playPosTick;
            }
        }

        public void PlayMetronome(bool enabled) {
            MetronomeEnabled = enabled;
            metronomeEngine.SetEnabled(
                enabled,
                PlayingMaster ? DocManager.Inst.Project.timeAxis : null,
                PlayingMaster ? DocManager.Inst.playPosTick : -1);
        }

        private void StartPlayback(double startMs, MasterAdapter masterAdapter) {
            toneGenerator.EndAllTones();
            this.startMs = startMs;
            playbackStartTick = StartTick;
            playheadHoldMs = null;
            metronomeEngine.StartPlayback(DocManager.Inst.Project.timeAxis, playbackStartTick);
            var start = TimeSpan.FromMilliseconds(startMs);
            Log.Information($"StartPlayback at {start}");
            masterMix = masterAdapter;
            AudioOutput.Stop();
            AudioOutput.Init(masterMix);
            AudioOutput.Play();
        }

        private void Render(UProject project, int tick, int endTick, int trackNo) {
            int sessionGeneration = playbackRenderGeneration;
            Task.Run(() => {
                try {
                    RenderEngine engine = new RenderEngine(project, startTick: tick, endTick: endTick, trackNo: trackNo);
                    var result = engine.RenderMixdown(
                        DocManager.Inst.MainScheduler, ref renderCancellation, wait: false, applyMixFx: true, planner: MixPlanner);
                    if (sessionGeneration != playbackRenderGeneration) {
                        return;
                    }
                    var playbackAdapter = new MasterAdapter(new PlaybackMix(result.Item1, metronomeEngine));
                    // Hold mode: wait for pending phrases (today's behaviour), except
                    // in loop mode where a pending phrase must not stall the clock.
                    // Failed phrases never hold in either mode.
                    playbackAdapter.HoldWhenUnready = loopEndTick <= 0;
                    playbackAdapter.SetPosition((int)(project.timeAxis.TickPosToMsPos(tick) * 44100 / 1000) * 2);
                    faders = result.Item2;
                    PlayingMaster = true;
                    StartPlayback(project.timeAxis.TickPosToMsPos(tick), playbackAdapter);
                    StartingToPlay = false;
                    Task.Factory.StartNew(() => {
                        DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
                    }, CancellationToken.None, TaskCreationOptions.None, DocManager.Inst.MainScheduler);
                } catch (Exception e) {
                    Log.Error(e, "Failed to render.");
                    StopPlayback();
                    var customEx = new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", e);
                    Task.Factory.StartNew(() => {
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    }, CancellationToken.None, TaskCreationOptions.None, DocManager.Inst.MainScheduler);
                }
            });
        }

        void InvalidatePlaybackForProjectChange() {
            if (!Preferences.Default.ExperimentalInvalidatePlaybackOnEdit) {
                return;
            }
            playbackMixDirty = true;
            bool isActivelyPlaying = PlayingMaster
                && AudioOutput.PlaybackState == PlaybackState.Playing;
            if (isActivelyPlaying) {
                return;
            }
            playbackRenderGeneration++;
            if (masterMix != null || pausedWithMix
                || AudioOutput.PlaybackState == PlaybackState.Paused
                || StartingToPlay) {
                StopPlayback();
            }
            renderCancellation?.Cancel();
        }

        /// <summary>
        /// After solo/mute, VolumeChange already retargets live faders. Never stop
        /// the transport here — that caused a hitch when switching solo between tracks.
        /// Only drop a <em>paused</em> warm mix when muted tracks may be missing from
        /// the session (<see cref="Preferences.SerializablePreferences.SkipRenderingMutedTracks"/>),
        /// so the next Play rebuilds with the unmuted tracks included.
        /// </summary>
        void DiscardWarmMixAfterSoloMuteChange() {
            if (PlayingMaster || StartingToPlay) {
                return;
            }
            if (!pausedWithMix && masterMix == null) {
                return;
            }
            if (!Preferences.Default.SkipRenderingMutedTracks) {
                // Warm mix faders were already corrected via VolumeChange; keep it.
                return;
            }
            pausedWithMix = false;
            masterMix = null;
            faders = null;
        }

        /// <summary>
        /// Cancels in-flight playback/pre-render work and clears the progress bar.
        /// Does not cancel export. Also drops any incomplete playback mix so
        /// HoldWhenUnready cannot hang forever on phrases that will never arrive;
        /// the next Play starts a fresh render pass.
        /// </summary>
        public void CancelActiveRender() {
            renderCancellation?.Cancel();
            playbackRenderGeneration++;
            StartingToPlay = false;
            // Incomplete mix after a cancelled RenderRequests would wait forever
            // under HoldWhenUnready; warm-resume would replay that dead mix.
            if (masterMix != null || pausedWithMix || PlayingMaster
                || AudioOutput.PlaybackState == PlaybackState.Playing
                || AudioOutput.PlaybackState == PlaybackState.Paused) {
                StopPlayback();
            }
            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, string.Empty));
        }

        public void UpdatePlayPos() {
            if (AudioOutput != null && AudioOutput.PlaybackState == PlaybackState.Playing && PlayingMaster) {
                var currentMasterMix = masterMix;
                if (currentMasterMix == null) {
                    return;
                }
                double currentMs = GetPlayheadClockMs(currentMasterMix);
                var timeAxis = DocManager.Inst.Project.timeAxis;
                int tick = timeAxis.MsPosToTickPos(currentMs);
                if (loopEndTick > 0 && tick >= loopEndTick) {
                    Play(DocManager.Inst.Project, tick: loopStartTick, endTick: loopEndTick);
                    return;
                }
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(tick, currentMasterMix.IsWaiting));
            } else if (AudioOutput != null && AudioOutput.PlaybackState == PlaybackState.Stopped && PlayingMaster) {
                if (loopEndTick > 0) {
                    Play(DocManager.Inst.Project, tick: loopStartTick, endTick: loopEndTick);
                    return;
                }
            }
        }

        /// <summary>
        /// Post-fader peak for a track since the last poll (0 when not playing / no fader).
        /// </summary>
        public bool TryGetTrackPeak(int trackNo, out float peak) {
            peak = 0;
            if (!PlayingMaster || faders == null || trackNo < 0 || trackNo >= faders.Count) {
                return false;
            }
            peak = faders[trackNo].ConsumePeak();
            return true;
        }

        /// <summary>Fractional project tick from the audio clock for smooth UI scrolling.</summary>
        public bool TryGetSmoothPlayTick(out double tick) {
            tick = 0;
            if (AudioOutput == null || AudioOutput.PlaybackState != PlaybackState.Playing || !PlayingMaster) {
                return false;
            }
            var currentMasterMix = masterMix;
            if (currentMasterMix == null) {
                return false;
            }
            double currentMs = GetPlayheadClockMs(currentMasterMix);
            var timeAxis = DocManager.Inst.Project.timeAxis;
            int baseTick = timeAxis.MsPosToTickPos(currentMs);
            double tickStartMs = timeAxis.TickPosToMsPos(baseTick);
            double tickEndMs = timeAxis.TickPosToMsPos(baseTick + 1);
            double span = tickEndMs - tickStartMs;
            double frac = span > 1e-6 ? Math.Clamp((currentMs - tickStartMs) / span, 0, 1) : 0;
            tick = baseTick + frac;
            return true;
        }

        /// <summary>
        /// Playback clock in project ms. While the mix holds for render, reuse the
        /// first held sample so the playhead freezes instead of jittering.
        /// </summary>
        double GetPlayheadClockMs(MasterAdapter mix) {
            double ms = (AudioOutput.GetPosition() / sizeof(float) - mix.Waited / 2) * 1000.0 / 44100;
            double currentMs = startMs + ms;
            if (mix.IsWaiting) {
                playheadHoldMs ??= currentMs;
                return playheadHoldMs.Value;
            }
            playheadHoldMs = null;
            return currentMs;
        }

        public static float DecibelToVolume(double db) {
            return (db <= -24) ? 0 : (float)MusicMath.DecibelToLinear((db < -16) ? db * 2 + 16 : db);
        }

        // Exporting mixdown
        public async Task RenderMixdown(UProject project, string exportPath, int startTick = 0, int endTick = -1) {
            await Task.Run(() => {
                try {
                    RenderEngine engine = new RenderEngine(project, startTick, endTick);
                    var (startMs, endMs) = ExportRangeMs(project, startTick, endTick);
                    // A throwaway planner: the export session must not clobber a live
                    // playback session on the shared planner.
                    var planner = new MixPlanner();
                    var projectMix = engine.RenderMixdown(
                        DocManager.Inst.MainScheduler, ref exportCancellation, wait: true, applyMixFx: true, planner).Item1;
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Exporting to {exportPath}."));

                    CheckFileWritable(exportPath);
                    WaveFileWriter.CreateWaveFile16(exportPath, new ExportAdapter(projectMix, startMs, endMs));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Exported to {exportPath}."));
                } catch (IOException ioe) {
                    var customEx = new MessageCustomizableException($"Failed to export {exportPath}.", $"<translate:errors.failed.export>: {exportPath}", ioe);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Failed to export {exportPath}."));
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to render.", $"<translate:errors.failed.render>: {exportPath}", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Failed to render."));
                }
            });
        }

        // Exporting each tracks
        public async Task RenderToFiles(UProject project, string exportPath, int startTick = 0, int endTick = -1) {
            await Task.Run(() => {
                string file = "";
                try {
                    RenderEngine engine = new RenderEngine(project, startTick, endTick);
                    var (startMs, endMs) = ExportRangeMs(project, startTick, endTick);
                    // A throwaway planner: the export session must not clobber a live
                    // playback session on the shared planner.
                    var planner = new MixPlanner();
                    var trackMixes = engine.RenderTracks(DocManager.Inst.MainScheduler, ref exportCancellation, planner);
                    for (int i = 0; i < trackMixes.Count; ++i) {
                        if (trackMixes[i] == null || i >= project.tracks.Count || project.tracks[i].Muted) {
                            continue;
                        }
                        file = PathManager.Inst.GetExportPath(exportPath, project.tracks[i]);
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Exporting to {file}."));

                        CheckFileWritable(file);
                        WaveFileWriter.CreateWaveFile16(file, new ExportAdapter(trackMixes[i], startMs, endMs).ToMono(1, 0));
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Exported to {file}."));
                    }
                } catch (IOException ioe) {
                    var customEx = new MessageCustomizableException($"Failed to export {file}.", $"<translate:errors.failed.export>: {file}", ioe);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Failed to export {file}."));
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to render.", "<translate:errors.failed.render>", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Failed to render."));
                }
            });
        }

        private static (double startMs, double endMs) ExportRangeMs(UProject project, int startTick, int endTick) {
            if (endTick == -1) {
                return (0, double.PositiveInfinity);
            }
            return (project.timeAxis.TickPosToMsPos(startTick), project.timeAxis.TickPosToMsPos(endTick));
        }

        private void CheckFileWritable(string filePath) {
            if (!File.Exists(filePath)) {
                return;
            }
            using (FileStream fp = File.Open(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) {
                return;
            }
        }

        /// <summary>
        /// Keeps the background pre-render off the ONNX locks until the token is disposed:
        /// the pass in flight is cancelled and a fresh one is scheduled on release.
        /// </summary>
        public IDisposable HoldPreRender() {
            lock (preRenderGate) {
                preRenderHolders++;
                // A pass this gate cancels is owed a replacement. A paused warm mix
                // keeps its own render task, and with nothing in flight there is nothing to restart.
                if (!PlayingMaster && masterMix == null && renderCancellation != null) {
                    preRenderDeferred = true;
                    CancelPreRender(renderCancellation);
                }
            }
            return new PreRenderHold(this);
        }

        /// <summary>
        /// Cancels cooperatively: the render lane checks the token between phrases and before
        /// each inference, never inside a Run or a session teardown.
        /// </summary>
        static void CancelPreRender(CancellationTokenSource? cancellation) {
            try {
                cancellation?.Cancel();
            } catch (ObjectDisposedException) {
                // A newer pass already replaced and disposed this one.
            }
        }

        void ReleasePreRender() {
            lock (preRenderGate) {
                if (preRenderHolders > 0) {
                    preRenderHolders--;
                }
            }
            RunDeferredPreRender();
        }

        /// <summary>
        /// Starts the pass a hold or a notification left owed. Only a stopped transport has
        /// nothing to protect: a live session asks for its own pass through
        /// <see cref="PreRenderNotification"/>.
        /// </summary>
        void RunDeferredPreRender() {
            bool force;
            lock (preRenderGate) {
                if (preRenderHolders > 0 || !preRenderDeferred) {
                    return;
                }
                // A warm paused mix still owns the render lane for background passes.
                // Forced retakes may proceed — they refresh phrase cache without needing
                // the warm mix to be discarded first.
                force = preRenderBypassEngineFilter;
                if (masterMix != null && !force) {
                    return;
                }
                preRenderDeferred = false;
            }
            if (force || Preferences.IsAnyPreRenderEngineEnabled()) {
                SchedulePreRender(force: force);
            }
        }

        sealed class PreRenderHold : IDisposable {
            PlaybackManager owner;

            public PreRenderHold(PlaybackManager owner) {
                this.owner = owner;
            }

            public void Dispose() {
                Interlocked.Exchange(ref owner, null)?.ReleasePreRender();
            }
        }

        void SchedulePreRender(bool force = false) {
            lock (preRenderGate) {
                if (force) {
                    preRenderBypassEngineFilter = true;
                }
                if (preRenderHolders > 0) {
                    preRenderDeferred = true;
                    return;
                }
                // Starting a pass swaps the cancellation source, and a paused warm mix is still
                // filling slots whose hashes a new pass would not match. Wait for stop or resume.
                // Forced retakes still run: they only refresh phrase cache / waveform, and the
                // warm mix already re-pulls failed slots on the next Play.
                if (!force && !preRenderBypassEngineFilter && !PlayingMaster && masterMix != null) {
                    preRenderDeferred = true;
                    return;
                }
                bool bypassEngineFilter = preRenderBypassEngineFilter;
                preRenderBypassEngineFilter = false;
                Log.Debug(bypassEngineFilter
                    ? "SchedulePreRender (forced, no engine filter)"
                    : "SchedulePreRender");
                // While playing, this pass takes over from the playback pass, so it has to
                // render from the playhead, not from the part being edited.
                // Install the new cancellation source under the gate too, or a holder arriving
                // in between would cancel only the old one and leave this pass running.
                var engine = new RenderEngine(
                    DocManager.Inst.Project,
                    focusPart: PlayingMaster ? null : preRenderFocusPart,
                    focusTick: PlayingMaster ? DocManager.Inst.playPosTick : preRenderFocusTick);
                engine.PreRenderProject(ref renderCancellation, MixPlanner, bypassEngineFilter);
            }
        }

        #region ICmdSubscriber

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is SeekPlayPosTickNotification) {
                var _cmd = cmd as SeekPlayPosTickNotification;
                int tick = _cmd!.playPosTick;
                bool forceFresh = Preferences.Default.ExperimentalInvalidatePlaybackOnEdit && playbackMixDirty;
                // Playhead-only seek: keep a warm masterMix (same as Pause) so the next
                // Play can resume without re-running RenderRequests. StopPlayback only
                // when there is no mix or the mix is dirty after edits.
                if (!forceFresh && masterMix != null) {
                    var timeAxis = DocManager.Inst.Project.timeAxis;
                    startMs = timeAxis.TickPosToMsPos(tick);
                    masterMix.SetPosition((int)(startMs * 44100 / 1000) * 2);
                    AudioOutput.Stop();
                    pausedWithMix = true;
                    PlayingMaster = false;
                    metronomeEngine.Stop();
                    loopEndTick = -1;
                    playheadHoldMs = null;
                    PhraseWaveformCache.FlushDeferredUi();
                    WaveformRefresh.Flush();
                } else {
                    StopPlayback();
                }
                playbackStartTick = tick;
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(tick, false, _cmd.pause));
            } else if (cmd is VolumeChangeNotification) {
                var _cmd = cmd as VolumeChangeNotification;
                if (faders != null && faders.Count > _cmd.TrackNo) {
                    // Soft-ramp only: instant SetScaleToTarget clicks when solo switches.
                    faders[_cmd.TrackNo].Scale = DecibelToVolume(_cmd.Volume);
                }
            } else if (cmd is SoloTrackNotification) {
                // Solo changes which tracks are effectively muted and which phrases
                // belong in the mix. Drop any warm paused mix so the next Play
                // rebuilds faders/slots from current Muted flags.
                DiscardWarmMixAfterSoloMuteChange();
            } else if (cmd is PanChangeNotification) {
                var _cmd = cmd as PanChangeNotification;
                if (faders != null && faders.Count > _cmd!.TrackNo) {
                    faders[_cmd.TrackNo].Pan = (float)_cmd.Pan;
                }
            } else if (cmd is TrackChangeMixFxCommand) {
                // Mix FX are baked into the per-track signal chain created at playback render time.
                // Simplest correct behavior is to stop playback so the next play recreates the mix with updated FX.
                StopPlayback();
            } else if (cmd is BpmCommand ||
                cmd is TimeSignatureCommand ||
                cmd is AddTempoChangeCommand ||
                cmd is DelTempoChangeCommand ||
                cmd is AddTimeSigCommand ||
                cmd is DelTimeSigCommand) {
                if (PlayingMaster && MetronomeEnabled) {
                    metronomeEngine.UpdateSchedule(DocManager.Inst.Project.timeAxis, DocManager.Inst.playPosTick);
                }
            } else if (cmd is LoadProjectNotification) {
                StopPlayback();
                renderCancellation?.Cancel();
                exportCancellation?.Cancel();
                MixPlanner.Clear();
                playbackRenderGeneration++;
                preRenderFocusPart = null;
                preRenderFocusTick = -1;
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(0));
            } else if (cmd is LoadPartNotification loadPart) {
                preRenderFocusPart = loadPart.part as UVoicePart;
                preRenderFocusTick = loadPart.tick;
            } else if (cmd is FocusNoteNotification focusNote) {
                preRenderFocusPart = focusNote.part as UVoicePart;
                preRenderFocusTick = focusNote.part?.position + focusNote.note.position ?? preRenderFocusTick;
            } else if (cmd is SetPlayPosTickNotification setPlayPosTick) {
                preRenderFocusTick = setPlayPosTick.playPosTick;
            } else if (cmd is PreRenderNotification preRender) {
                InvalidatePlaybackForProjectChange();
                if (preRender.part is UVoicePart voicePart) {
                    preRenderFocusPart = voicePart;
                }
                if (preRender.focusTick >= 0) {
                    preRenderFocusTick = preRender.focusTick;
                }
            }
            if (cmd is LoadProjectNotification) {
                if (Util.Preferences.IsAnyPreRenderEngineEnabled()) {
                    SchedulePreRender();
                }
            } else if (cmd is PreRenderNotification pre) {
                if (!(pre.force || Util.Preferences.IsAnyPreRenderEngineEnabled())) {
                    return;
                }
                if (pre.force) {
                    // DiffSinger Shift+R / preset apply: render now even if background
                    // pre-render for that engine is off. Plushie local retake stays separate
                    // and still only runs inside PlushieRenderer on a real render/Play.
                    SchedulePreRender(force: true);
                    return;
                }
                // Coalesce rapid EndUndoGroup storms into one pass.
                int gen = Interlocked.Increment(ref preRenderDebounceGen);
                Task.Delay(50).ContinueWith(_ => {
                    if (gen != Volatile.Read(ref preRenderDebounceGen)) {
                        return;
                    }
                    DocManager.Inst.PostOnUIThread?.Invoke(() => SchedulePreRender());
                });
            }
        }

        #endregion
    }
    public class WaveformReadyNotification : UNotification {
        public override string ToString() => "Waveform rendered and ready";
    }
}

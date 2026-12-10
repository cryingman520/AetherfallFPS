using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using AetherfallFPS.World;

namespace AetherfallFPS.Combat
{
    internal sealed class CanyonSoundscape : IDisposable
    {
        private const int Rate = 24000;
        // Keep the one-shot entrance ramp, but never replay that ramp in steady rain.
        private const int RainJoin = Rate / 100;
        private readonly Random _variation = new(18217);
        private SoundEffect _carbine, _stone, _metal, _shield, _healthHit, _step, _mechanism, _thunder, _weather, _gateWarning, _jammerExposed, _gateSecured, _scoutBolt;
        private bool _heardLiveTemple, _heardAdvance, _basinArrivalPending, _heardLiveRun;
        private SoundEffect _suitPowerDown, _receiverReply;
        private SoundEffect _cellSeat, _cellReady, _cellTravel;
        private float _cellTravelDelay;
        private float _receiverReplyDelay; // active seconds left for one optional locating pulse
        private SoundEffect _receiverWake, _receiverLocked, _receiverLost, _basinArrival, _rampArrival, _templeApproach, _templeVictory;
        private SoundEffectInstance _rain, _roofRain;
        // Restarting a previously heard shower resumes at an arbitrary loud
        // sample, not its authored entrance ramp. Ease just that weather edge.
        private float _showerReturn = 1f;
        private SoundEffect _roofDrops, _soffitReturn, _shoreSoleReturn, _templeSoleReturn;
        private SoundEffect _shoreLandingReturn, _templeLandingReturn;
        private CanyonPropsBuilder _listenerProps;
        private SoundEffect _splash, _landingBody, _pavedStep;
        private SoundEffectInstance _landSole, _landWater, _landPaving;
        private float _landSoleGain, _landWaterGain, _landPavingGain;
        private bool _sawSupport, _splashedInAir;
        private bool _aboveLakeLast;
        private float _previousFeetY;
        private float _airTime, _peakFeet;
        // The hiss belongs to the eastern chute's mouth, not to rain over the whole lake.
        // Allocate its native buffer and one voice only on the first audible visit.
        private SoundEffect _chute;
        private SoundEffectInstance _chuteLoop;
        private SoundEffectInstance _wetSole, _wetSplash;
        private float _wetSoleGain, _wetSplashGain;
        // A pitched-down sole can just outlast the next sprint stride. Keep both
        // tails, so stepping ashore doesn't change how pause and mute behave.
        private readonly (SoundEffectInstance Voice, float Gain)[] _drySoles = new (SoundEffectInstance, float)[4]; // two alternating slots per dry surface
        private int _nextDrySole;
        private bool _stepsPaused;
        // The 520 ms carbine report overlaps subsequent shots (145 ms minimum interval).
        // Own its voices so a pause, live SFX slider or run reset also reaches the echo.
        private readonly SoundEffectInstance[] _reports = new SoundEffectInstance[4];
        // Own short contact and mechanism sounds as well as enemy chirps.
        // A pause, live volume change or restart also applies to their ringing tails.
        private readonly List<(SoundEffect Sample, SoundEffectInstance Voice, float Gain)> _transients = new();
        private bool _transientsPaused;
        private int _nextReport;
        private bool _reportsPaused;
        // A roll lasts almost three seconds, long enough to cross a gameplay pause or mute.
        private SoundEffectInstance _thunderRoll;
        private Vector3 _strikeBearing, _strikeDirection;
        // Long route motifs belong to the active run, unlike transient impact/step foley.
        private SoundEffectInstance _routeCue;
        private float _routeCueGain;
        private float _routeRelease = 1f;
        private bool _routeEnded, _victoryVoice, _templeApproachVoice;
        private bool _gateWarningVoice, _receiverWakeVoice;
        private float _scoreHeadroom;
        // The receiver powering up is a sound in the forecourt. The subsequent
        // lock/loss packets and victory motif are acknowledgments for the player.
        private Vector3 _listenerFeet, _listenerRight, _routeEmitter;
        private float _routeWidth; // zero for non-diegetic status signals and music.
        private bool _gateBellVoice, _levelBearing;
        private float _worldCueGain = 1f;
        private float _gateBellRange = 1f; // distance only; the score must not pump as the listener turns.
        private float RouteGain => _routeCueGain * _volume * _worldCueGain *
            (_routeRelease * _routeRelease * (3f - 2f * _routeRelease));
        private SoundEffect _duskScore, _pursuitScore;
        private SoundEffectInstance _duskLoop, _pursuitLoop;
        private float _tension;
        private float _duskDuck; // 0: ordinary mix, 1: settled ending mix.
        private float _stepDistance;
        private bool _rightFootNext;
        private float _volume;
        private int _thunderCycle;
        private int _lastWeatherStrike = -1;

        // Only deterministic sample bytes outlive a run. Every sound effect and
        // playback instance stays owned by its soundscape and is disposed on exit.
        private static class Samples
        {
            private static byte[] CreateCarbine() => CreatePcm(0.52f, 41, (t, noise, low) =>
                noise * 0.76f * MathF.Exp(-t * 59f)
                + MathF.Sin(MathF.Tau * (95f * t + 2.1f * (1f - MathF.Exp(-t * 30f)))) * 0.54f * MathF.Exp(-t * 24f)
                + low * (0.33f * Echo(t, 0.083f, 11f) + 0.22f * Echo(t, 0.174f, 8f)));
            // The local pulse stays on the sightline. The two existing canyon returns
            // open to opposite sides only after the direct sound; mono speakers retain
            // the original report, and automatic fire still uses the same four voices.
            internal static readonly Lazy<byte[]> CarbineRoom = new(() => WidenRoom(CreateCarbine(),
                Rate * 83 / 1000, Rate * 174 / 1000, 0.13f, Rate * 83 / 1000, Rate * 8 / 1000));
            // A single short, dark reflection off the overhead stone, not another shot.
            // Use only the centered direct transient (the canyon returns start at 83 ms).
            internal static readonly Lazy<byte[]> Soffit = new(() =>
            {
                const int delay = Rate * 14 / 1000, body = Rate * 64 / 1000;
                byte[] direct = CarbineRoom.Value, pcm = new byte[(delay + body) * 2];
                float filtered = 0f;
                for (int i = 0; i < body; ++i)
                {
                    int k = i * 4;
                    short x = (short)(direct[k] | direct[k + 1] << 8);
                    filtered += .34f * (x - filtered);
                    float tail = MathF.Min(1f, (body - 1 - i) / (float)(Rate / 100));
                    short y = (short)MathF.Round(filtered * tail);
                    int at = 2 * (delay + i);
                    pcm[at] = (byte)y; pcm[at + 1] = (byte)(y >> 8);
                }
                return pcm;
            });
            internal static readonly Lazy<byte[]> Stone = new(() => CreatePcm(0.20f, 764, (t, noise, low) =>
                low * 1.5f * MathF.Exp(-t * 29f) + noise * 0.29f * MathF.Exp(-t * 72f)
                + Grit(t - 0.067f, low, noise) + 0.53f * Grit(t - 0.119f, low, noise)));
            // The world-contact effect throws chips, but its initial thud coincides
            // with the carbine report. Two short, unequal grains settle behind it.
            // Shape the existing seeded noise; no pitched hit marker or extra voice.
            private static float Grit(float age, float low, float noise)
            {
                if (age <= 0f || age >= 0.046f) return 0f;
                float edge = MathF.Min(1f, MathF.Min(age / 0.002f, (0.046f - age) / 0.012f));
                return edge * edge * (3f - 2f * edge) * MathF.Exp(-83f * age)
                    * (0.41f * (noise - low) + 0.37f * low);
            }
            internal static readonly Lazy<byte[]> Metal = new(() => CreatePcm(0.26f, 971, (t, noise, low) =>
                (MathF.Sin(6560f * t) + MathF.Sin(8973f * t) * 0.52f) * 0.36f * MathF.Exp(-t * 28f)
                + noise * 0.21f * MathF.Exp(-t * 60f) + PlateRing(t)));
            // The direct strike sits underneath the carbine attack. Let the thin
            // target plate sing out through its tail, without a second strike or
            // a HUD beep. Its inharmonic modes share the original foley pitch.
            private static float PlateRing(float t)
            {
                float u = Math.Clamp((t - 0.032f) / 0.029f, 0f, 1f);
                if (u <= 0f) return 0f;
                float tail = Math.Clamp((0.24f - t) / 0.043f, 0f, 1f);
                float gain = u * u * (3f - 2f * u) * tail * tail * (3f - 2f * tail);
                float age = t - 0.032f;
                return gain * (0.29f * MathF.Exp(-20f * age) * MathF.Sin(MathF.Tau * 1761f * t)
                    + 0.15f * MathF.Exp(-32f * age) * MathF.Sin(MathF.Tau * 2479f * t));
            }
            // A shield impact is a response from the suit, not a metallic world hit.
            // A short glassy falling ripple keeps its direction and leaves room for
            // another hit. The shared foley pitch sequence remains untouched.
            internal static readonly Lazy<byte[]> Shield = new(() => CreatePcm(0.26f, null, (t, _, _) =>
            {
                float attack = MathF.Min(t / 0.0025f, 1f);
                float release = Math.Clamp((0.26f - t) / 0.035f, 0f, 1f);
                float envelope = attack * attack * (3f - 2f * attack)
                    * release * release * (3f - 2f * release);
                // Instantaneous pitch falls from 960 to 512 Hz; the slower
                // overtone beats slightly against it like a vibrating membrane.
                float phase = MathF.Tau * (500f * t + 32.857143f * (1f - MathF.Exp(-14f * t)));
                return envelope * (0.32f * MathF.Sin(phase) * MathF.Exp(-16f * t)
                    + 0.21f * MathF.Sin(phase * 1.96f) * MathF.Exp(-21f * t)
                    + 0.11f * MathF.Sin(phase * 3.02f) * MathF.Exp(-47f * t));
            }));
            // Unshielded damage should not sound like the player's shot hitting rock.
            // One close, muffled impact and a smaller suit rebound; a low midrange
            // harmonic carries the cue on small speakers without another HUD alarm.
            internal static readonly Lazy<byte[]> HealthHit = new(() => CreatePcm(0.20f, 1471, (t, noise, low) =>
                SuitThump(t) + 0.39f * SuitThump(t - 0.069f)
                + (0.33f * low + 0.035f * noise) * MathF.Exp(-71f * t)));
            private static float SuitThump(float age)
            {
                if (age < 0f) return 0f;
                float phase = MathF.Tau * (103f * age + 1.84f * (1f - MathF.Exp(-38f * age)));
                float env = MathF.Min(1f, age / 0.003f) * MathF.Exp(-38f * age);
                return env * (0.51f * MathF.Sin(phase) + 0.16f * MathF.Sin(phase * 2.61f));
            }
            internal static readonly Lazy<byte[]> Step = new(() => CreateSole(false));
            // A footfall under either stone crossing gets one short, diffuse return.
            // Both surfaces share the low sole body; the direct heel and grit stay local.
            // The taller sanctuary soffit has the longer path back to the ear.
            internal static readonly Lazy<byte[]> ShoreSoleReturn = new(() => CreateSoleReturn(Step.Value, 39));
            internal static readonly Lazy<byte[]> TempleSoleReturn = new(() => CreateSoleReturn(Step.Value, 55));
            internal static readonly Lazy<byte[]> ShoreLandingReturn = new(() => CreateSoleReturn(Landing.Value, 39));
            internal static readonly Lazy<byte[]> TempleLandingReturn = new(() => CreateSoleReturn(Landing.Value, 55));
            private static byte[] CreateSoleReturn(byte[] sole, int delayMs)
            {
                int delay = Rate * delayMs / 1000, frames = Rate * 10 / 100;
                byte[] pcm = new byte[2 * (delay + frames)];
                float body = 0f;
                for (int i = 0; i < frames; i++)
                {
                    short foot = (short)(sole[2*i] | sole[2*i+1] << 8);
                    body += .27f * (foot - body);
                    float tail = MathF.Min(1f, (frames-1-i) / (float)(Rate/100));
                    short tap = (short)MathF.Round(body * tail);
                    pcm[2*(delay+i)] = (byte)tap;
                    pcm[2*(delay+i)+1] = (byte)(tap >> 8);
                }
                return pcm;
            }
            internal static readonly Lazy<byte[]> PavedStep = new(() => CreateSole(true));
            private static byte[] CreateSole(bool paved) => CreatePcm(0.20f, 7614, (t, noise, low) =>
            {
                float sole = (low * 1.30f + noise * 0.23f) * MathF.Exp(-t * 29f) + noise * 0.39f * Echo(t, 0.035f, 44f);
                if (!paved) return sole;
                // Two brief, damped contacts against the dressed stone: heel, then toe.
                // Leave the grit and tail intact, and use the stride's existing pitch.
                return sole + Contact(t - 0.002f) + 0.51f * Contact(t - 0.038f);
                static float Contact(float age)
                {
                    if (age < 0f || age >= 0.042f) return 0f;
                    float env = MathF.Min(1f, age / 0.0015f) * MathF.Min(1f, (0.042f - age) / 0.006f) * MathF.Exp(-86f * age);
                    return env * (0.28f * MathF.Sin(MathF.Tau * 906f * age) + 0.17f * MathF.Sin(MathF.Tau * 1673f * age));
                }
            });
            // Shoe entry, a short sheet of water and a pair of displaced air bubbles.
            // The sample is generated once; its dry/wet mix comes from actual immersion.
            internal static readonly Lazy<byte[]> Splash = new(() => CreatePcm(0.176f, 2309, (t, noise, low) =>
                (0.68f * low + 0.19f * noise) * MathF.Exp(-t * 30f)
                + low * (0.94f * Echo(t, 0.024f, 23f) + 0.49f * Echo(t, 0.052f, 34f))
                + 0.25f * WaterBubble(t - 0.016f, 270f) + 0.15f * WaterBubble(t - 0.069f, 450f)));
            // A sole compresses before its short gritty rebound. The ordinary stride
            // and splash keep their existing samples and independent pitch sequence.
            internal static readonly Lazy<byte[]> Landing = new(() => CreatePcm(0.31f, 8231, (t, noise, low) =>
            {
                float phase = MathF.Tau * (64f * t + 1.15f * (1f - MathF.Exp(-26f * t)));
                return 0.56f * MathF.Sin(phase) * MathF.Exp(-t * 22f)
                    + low * 0.82f * MathF.Exp(-t * 24f)
                    + (low * 0.60f + noise * 0.13f) * Echo(t, 0.033f, 28f);
            }));
            internal static readonly Lazy<byte[]> Mechanism = new(() => CreatePcm(0.12f, 386, (t, noise, low) =>
                (noise * 0.45f + MathF.Sin(t * 2033f) * 0.21f) * MathF.Exp(-t * 82f)
                + (noise * 0.33f + low * 0.55f) * Echo(t, 0.047f, 60f)));
            // A short fibrous slide as the spent power cell moves out of the grip.
            // Smooth pressure opens and closes the filtered scrape; no latch/ready beep.
            internal static readonly Lazy<byte[]> CellTravel = new(() => CreatePcm(0.155f, 6217, (t, noise, low) =>
            {
                float u = t / 0.155f;
                float contact = MathF.Sin(MathF.PI * u);
                float ridges = 0.72f + 0.28f * MathF.Sin(MathF.Tau * (54f * t - 117f * t * t));
                return contact * contact * ridges * (1.44f * low + 0.17f * noise);
            }));
            // Seating is a short resonant contact; the receiver only sings when the
            // charge is actually available. No audio timer or scheduled second voice.
            internal static readonly Lazy<byte[]> CellSeat = new(() => CreatePcm(0.115f, 1418, (t, noise, low) =>
            {
                float phase = MathF.Tau * (144f * t + 0.66f * (1f - MathF.Exp(-65f * t)));
                return (0.59f * MathF.Sin(phase) + 0.23f * low) * MathF.Exp(-44f * t)
                    + (0.23f * noise + 0.14f * MathF.Sin(MathF.Tau * 1330f * t)) * Echo(t, 0.014f, 98f);
            }));
            internal static readonly Lazy<byte[]> CellReady = new(() => CreatePcm(0.092f, null, (t, _, _) =>
            {
                float phase = MathF.Tau * (1055f * t - 4.6f * (1f - MathF.Exp(-58f * t)));
                float envelope = MathF.Min(1f, t / 0.005f) * MathF.Exp(-46f * t);
                return envelope * (0.44f * MathF.Sin(phase) + 0.11f * MathF.Sin(2f * phase));
            }));
            internal static readonly Lazy<byte[]> Thunder = new(() => CreatePcm(2.9f, 529, (t, noise, low) =>
                (low * 0.97f + MathF.Sin(t * 211f + MathF.Sin(t * 24f)) * 0.35f)
                * MathF.Min(t * 7f, 1f) * MathF.Exp(-t * 1.34f)
                + noise * 0.10f * Echo(t, 0.08f, 8f)
                + ThunderReturn(t, low)));
            // Same gate bell: a short falling warning and an open fifth for clearance.
            // Bake the wall return into each cue so playback needs only one voice.
            internal static readonly Lazy<byte[]> GateWarning = new(() => CreatePcm(0.78f, null, (t, _, _) =>
                GateStrike(t, 293.66f, 10.8f) +
                0.81f * GateStrike(t - 0.20f, 261.63f, 12.6f) +
                0.19f * GateStrike(t - 0.32f, 261.63f, 11.8f)));
            // Three short, level beeps mark the exposed relay. The ambush alarm
            // falls in pitch and the all-clear rises: each asks for a different action.
            // After all three beeps, the lowering cradle coasts to a stop and
            // settles at the end of the relay's 0.85s entry. Keep the mechanism
            // on the existing route voice: pause, clearance and reset own its tail.
            internal static readonly Lazy<byte[]> JammerExposed = new(() => CreatePcm(1.04f, null, (t, _, _) =>
                RelayPing(t) + RelayPing(t - 0.14f) + RelayPing(t - 0.28f)
                + RelayCarriage(t)));
            internal static readonly Lazy<byte[]> GateSecured = new(() => CreatePcm(1.12f, null, (t, _, _) =>
                0.74f * GateStrike(t, 293.66f, 8.4f) +
                0.89f * GateStrike(t - 0.25f, 440f, 5.8f) +
                0.19f * GateStrike(t - 0.37f, 440f, 6.8f)));
            // One continuous carrier sweep marks the terminal powering up after the
            // last escort. No two-note latch, lost-link chirp, or victory chord yet.
            internal static readonly Lazy<byte[]> ReceiverWake = new(() => CreatePcm(0.68f, null, (t, _, _) =>
            {
                float rise = MathF.Min(1f, t / 0.085f);
                float tail = Math.Clamp((0.68f - t) / 0.26f, 0f, 1f);
                float envelope = rise * rise * (3f - 2f * rise) * tail * tail * (3f - 2f * tail);
                // The instantaneous carrier rises continuously from 185 to 370 Hz.
                float phase = MathF.Tau * (370f * t - 37f * (1f - MathF.Exp(-5f * t)));
                return envelope * (0.34f * MathF.Sin(phase) + 0.08f * MathF.Sin(2f * phase));
            }));
            // The receiver's short steady pilot tone is a bearing, not another
            // power-up, acquisition or loss. Its carrier matches the top of the wake.
            internal static readonly Lazy<byte[]> ReceiverReply = new(() => CreatePcm(0.44f, null, (t, _, _) =>
            {
                float attack = Math.Clamp(t / 0.035f, 0f, 1f);
                float release = Math.Clamp((0.44f - t) / 0.24f, 0f, 1f);
                float p = MathF.Tau * 370f * t;
                return attack * attack * (3f - 2f * attack) * release * release * (3f - 2f * release)
                    * MathF.Exp(-2.1f * t) * (0.48f * MathF.Sin(p) + 0.15f * MathF.Sin(2f * p));
            }));
            // A quiet rising fifth acknowledges acquisition, not a completed transmission.
            // Its falling counterpart means the player has left the receiver.
            // Keep the original latch. Two quiet, level packets fill the otherwise
            // silent hold: still sending, not a countdown or an early victory.
            // All three beats share the same pauseable, interruptible route voice.
            internal static readonly Lazy<byte[]> ReceiverLocked = new(() => CreatePcm(1.00f, null, (t, _, _) =>
                0.78f * LinkTone(t, 440f) + LinkTone(t - 0.105f, 659.25f)
                + LinkPacket(t - 0.44f) + LinkPacket(t - 0.83f)));
            // A short descending fifth is the receiver dropping lock, not the gate bell.
            internal static readonly Lazy<byte[]> ReceiverLost = new(() => CreatePcm(0.23f, null, (t, _, _) =>
                LinkTone(t, 659.25f) + 0.78f * LinkTone(t - 0.115f, 440f)));
            // A single bowed fifth swells into the open basin. It has neither the
            // hard attacks of the gate and ramp nor the terminal's rising carrier.
            internal static readonly Lazy<byte[]> BasinArrival = new(() => CreatePcm(0.72f, null, (t, _, _) =>
            {
                float a = Math.Clamp(t / 0.13f, 0f, 1f);
                float r = Math.Clamp((0.72f - t) / 0.38f, 0f, 1f);
                float env = a * a * (3f - 2f * a) * r * r * (3f - 2f * r);
                float p = MathF.Tau * 146.83f * t;
                return env * (0.31f * MathF.Sin(p) + 0.19f * MathF.Sin(1.5f * p)
                    + 0.10f * MathF.Sin(3f * p) + 0.04f * MathF.Sin(4.5f * p));
            }));
            // A musical widening of the first valley arrival, not a positional threat.
            // The dry bowed fifth stays in the middle and folds back to the original
            // exactly on a mono speaker. Two short staggered returns open the sides.
            internal static readonly Lazy<byte[]> BasinRoom = new(() => WidenRoom(BasinArrival.Value, Rate * 69 / 1000, Rate * 113 / 1000, 0.20f));
            // A quick lower two-note knock marks the Ramp, not the airy Temple.
            // A single mono voice carries both the direct knock and its short ledge return.
            private const float rampLength = 0.88f;
            internal static readonly Lazy<byte[]> RampArrival = new(() => CreatePcm(rampLength, null, (t, _, _) =>
                CueTail(t, rampLength) * (
                    0.88f * RampStrike(t, 196f, 7.0f) + RampKnockEdge(t, 1120f) +
                    0.82f * RampStrike(t - 0.17f, 233.08f, 7.8f) + 0.89f * RampKnockEdge(t - 0.17f, 1332f) +
                    0.16f * RampStrike(t - 0.32f, 233.08f, 9.3f))));
            // The temple has an airy open-fifth motif, distinct from the hard gate bell.
            // The approach leaves the B suspended; victory returns to A and opens the third.
            // Both reverberant tails are baked once; one voice per transition.
            private const float approachLength = 1.82f;
            private static byte[] CreateTempleApproach() => CreatePcm(approachLength, null, (t, _, _) =>
                CueTail(t, approachLength) * (
                    0.84f * TempleTone(t, 220f, 2.35f) +
                    0.68f * TempleTone(t - 0.29f, 329.63f, 2.65f) +
                    0.65f * TempleTone(t - 0.57f, 493.88f, 2.8f) +
                    0.12f * TempleTone(t - 0.77f, 493.88f, 3.7f)));
            // The three-note call crosses into the roofless stone forecourt.
            // Keep the first strike dry; short unequal wall returns open behind
            // the second note, not a second melody or a directional objective.
            internal static readonly Lazy<byte[]> ApproachCourt = new(() => WidenRoom(CreateTempleApproach(),
                Rate * 31 / 1000, Rate * 76 / 1000, 0.23f, Rate * 29 / 100, Rate * 15 / 100));
            private const float victoryLength = 2.42f;
            internal static readonly Lazy<byte[]> TempleVictory = new(() => CreatePcm(victoryLength, null, (t, _, _) =>
                CueTail(t, victoryLength) * (
                    0.72f * TempleTone(t, 220f, 2.15f) +
                    0.66f * TempleTone(t - 0.24f, 329.63f, 2.35f) +
                    0.69f * TempleTone(t - 0.49f, 440f, 1.90f) +
                    0.39f * TempleTone(t - 0.82f, 554.37f, 2.35f) +
                    0.28f * TempleTone(t - 0.82f, 659.25f, 2.50f) +
                    0.13f * TempleTone(t - 1.04f, 440f, 2.95f))));
            // Only the resolving major third opens out to the sides of the sanctuary.
            // Keep the first three notes centered and the whole mono fold-down unchanged.
            internal static readonly Lazy<byte[]> VictoryRoom = new(() => WidenRoom(TempleVictory.Value,
                Rate * 37 / 1000, Rate * 83 / 1000, 0.24f, Rate * 82 / 100, Rate * 18 / 100));
            // A suit winding down under the defeat card, not a receiver packet.
            // Let the final hit land first. A continuous falling motor pitch
            // avoids confusing this with a two-note link loss or a musical victory.
            internal static readonly Lazy<byte[]> SuitPowerDown = new(() => CreatePcm(0.70f, null, (t, _, _) =>
            {
                float u = t - 0.075f;
                if (u <= 0f) return 0f;
                float attack = Math.Clamp(u / 0.045f, 0f, 1f);
                float release = Math.Clamp((0.625f - u) / 0.35f, 0f, 1f);
                float envelope = attack * attack * (3f - 2f * attack) * release * release * (3f - 2f * release);
                // 174 -> 84 Hz, with a quiet overtone that remains audible on small speakers.
                float phase = MathF.Tau * (80f * u + 18.8f * (1f - MathF.Exp(-5f * u)));
                return envelope * (0.34f * MathF.Sin(phase) + 0.18f * MathF.Sin(phase * 2f));
            }));
            internal static readonly Lazy<byte[]> ScoutBolt = new(() => CreatePcm(0.29f, 627, (t, noise, low) =>
                MathF.Sin(MathF.Tau * (133f * t + 9.4f * (1f - MathF.Exp(-t * 35f)))) * 0.54f * MathF.Exp(-t * 15f)
                + (noise * 0.36f + low * 0.24f) * MathF.Exp(-t * 37f)
                + low * 0.26f * Echo(t, 0.08f, 19f)));
            internal static readonly Lazy<byte[]> Chute = new(() =>
            {
                // Independent, seeded stream. A low wash swells under the fine spray;
                // two different envelopes stop it sounding like the rain noise bed.
                float body = 0f;
                return CreatePcm(3.75f, 9539, (t, noise, low) =>
                {
                    body += (low - body) * 0.032f;
                    float phase = MathF.Tau * t / 3.75f;
                    float swell = 0.86f + 0.09f * MathF.Sin(phase) + 0.05f * MathF.Sin(3f * phase + 0.8f);
                    return (body * 2.4f + low * 0.67f) * swell
                        + (noise - low) * (0.065f + 0.020f * MathF.Sin(2f * phase + 0.6f));
                }, RainJoin);
            });
            internal static readonly Lazy<byte[]> RoofDrops = new(CreateRoofDrops);
            // The four-second recording carries the continuous droplets, not a
            // second gust clock. A resumed shower must follow the visible rain.
            internal static readonly Lazy<byte[]> Weather = new(() => WidenRainField(CreatePcm(4f, 41, (_, noise, low) =>
                (noise * 0.28f + low * 0.75f) * 0.79f, RainJoin)));
        }

        public CanyonSoundscape()
        {
            try
            {
                // Synthesize the waterfall beside the other assets, not on the first
                // walking frame near the inlet. Subsequent entries reuse these bytes.
                _ = Samples.Chute.Value;
                _ = Samples.RoofDrops.Value;
                _carbine = new SoundEffect(Samples.CarbineRoom.Value, Rate, AudioChannels.Stereo);
                _soffitReturn = CreateEffect(Samples.Soffit);
                _stone = CreateEffect(Samples.Stone);
                _metal = CreateEffect(Samples.Metal);
                _shield = CreateEffect(Samples.Shield);
                _healthHit = CreateEffect(Samples.HealthHit);
                _step = CreateEffect(Samples.Step);
                _pavedStep = CreateEffect(Samples.PavedStep);
                _splash = CreateEffect(Samples.Splash);
                _landingBody = CreateEffect(Samples.Landing);
                _mechanism = CreateEffect(Samples.Mechanism);
                _cellSeat = CreateEffect(Samples.CellSeat);
                _cellTravel = CreateEffect(Samples.CellTravel);
                _cellReady = CreateEffect(Samples.CellReady);
                _thunder = CreateEffect(Samples.Thunder);
                _gateWarning = CreateEffect(Samples.GateWarning);
                _jammerExposed = CreateEffect(Samples.JammerExposed);
                _gateSecured = CreateEffect(Samples.GateSecured);
                _basinArrival = new SoundEffect(Samples.BasinRoom.Value, Rate, AudioChannels.Stereo);
                _rampArrival = CreateEffect(Samples.RampArrival);
                _templeApproach = new SoundEffect(Samples.ApproachCourt.Value, Rate, AudioChannels.Stereo);
                _templeVictory = new SoundEffect(Samples.VictoryRoom.Value, Rate, AudioChannels.Stereo);
                _receiverWake = CreateEffect(Samples.ReceiverWake);
                _receiverReply = CreateEffect(Samples.ReceiverReply);
                _receiverLocked = CreateEffect(Samples.ReceiverLocked);
                _receiverLost = CreateEffect(Samples.ReceiverLost);
                _scoutBolt = CreateEffect(Samples.ScoutBolt);
                _suitPowerDown = CreateEffect(Samples.SuitPowerDown);
                byte[] rainPcm = Samples.Weather.Value;
                _weather = new SoundEffect(rainPcm, 0, rainPcm.Length, Rate, AudioChannels.Stereo,
                    RainJoin, rainPcm.Length / 4 - RainJoin);
                _rain = _weather.CreateInstance();
                _rain.IsLooped = true;
                var mod = global::AetherfallFPS.AetherfallFPS.Instance;
                _duskScore = CreateDuskScore(mod.GetFileBytes("Audio/dusk.pcm"));
                _pursuitScore = new SoundEffect(mod.GetFileBytes("Audio/pursuit.pcm"), 22050, AudioChannels.Mono);
                _duskLoop = _duskScore.CreateInstance();
                _pursuitLoop = _pursuitScore.CreateInstance();
                _duskLoop.IsLooped = _pursuitLoop.IsLooped = true;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // Called by ResetRunToSpawn: neither stride nor the previous run’s fanfare carries over.
        public void ResetFootstepPhase()
        {
            StopReports();
            StopTransients();
            StopFootsteps();
            _listenerProps = null;
            _chuteLoop?.Stop();
            _roofRain?.Stop();
            _stepDistance = 0f;
            _rightFootNext = false;
            _sawSupport = _splashedInAir = _aboveLakeLast = false;
            _airTime = 0f;
            _tension = 0f;
            _duskDuck = _scoreHeadroom = _receiverReplyDelay = _cellTravelDelay = 0f;
            _heardLiveRun = _heardLiveTemple = _heardAdvance = _basinArrivalPending = _routeEnded = false;
            _duskLoop?.Stop();
            _pursuitLoop?.Stop();
            ReleaseRouteCue();
            // The weather clock survives a reset. A fork from the previous run
            // must not deliver its still-in-flight report to the fresh spawn.
            _showerReturn = 1f;
            _thunderCycle = Math.Max(_thunderCycle, _lastWeatherStrike + 1);
            ReleaseThunderRoll();
        }

        public void Move(float dt, float speed, bool grounded, bool storm, float time, float volume) =>
            Move(dt, speed, grounded, storm, time, volume, null, default);

        public void Move(float dt, float speed, bool grounded, bool storm, float time, float volume,
            CanyonTerrain terrain, Vector3 feet) =>
            Move(dt, speed, grounded, storm, time, volume, terrain, feet, Vector3.Zero);

        public void Move(float dt, float speed, bool grounded, bool storm, float time, float volume,
            CanyonTerrain terrain, Vector3 feet, Vector3 listenerRight) =>
            Move(dt, speed, grounded, storm, time, volume, terrain, feet, listenerRight, null);

        public void Move(float dt, float speed, bool grounded, bool storm, float time, float volume,
            CanyonTerrain terrain, Vector3 feet, Vector3 listenerRight, CanyonPropsBuilder props) =>
            Move(dt, speed, grounded, storm, time, volume, terrain, feet, listenerRight, props, false);

        public void Move(float dt, float speed, bool grounded, bool storm, float time, float volume,
            CanyonTerrain terrain, Vector3 feet, Vector3 listenerRight, CanyonPropsBuilder props, bool onRock)
        {
            float nextVolume = Math.Clamp(volume, 0f, 1f);
            if (_reportsPaused || nextVolume != _volume)
            {
                if (nextVolume <= 0.001f)
                    StopReports();
                else
                {
                    foreach (var voice in _reports)
                    {
                        if (voice == null) continue;
                        voice.Volume = 0.76f * nextVolume;
                        if (_reportsPaused && voice.State == SoundState.Paused)
                            voice.Resume();
                    }
                    _reportsPaused = false;
                }
            }
            if (_stepsPaused || nextVolume != _volume)
            {
                if (nextVolume <= 0.001f) StopFootsteps();
                else
                {
                    foreach (var (voice, gain) in _drySoles)
                    {
                        if (voice == null || voice.State == SoundState.Stopped) continue;
                        voice.Volume = gain * nextVolume;
                        if (_stepsPaused && voice.State == SoundState.Paused) voice.Resume();
                    }
                    if (_wetSplash != null)
                    {
                        _wetSplash.Volume = _wetSplashGain * nextVolume;
                        _wetSole.Volume = _wetSoleGain * nextVolume;
                        if (_stepsPaused)
                        {
                            if (_wetSplash.State == SoundState.Paused) _wetSplash.Resume();
                            if (_wetSole.State == SoundState.Paused) _wetSole.Resume();
                        }
                    }
                    ResumeLandingVoice(_landSole, _landSoleGain);
                    ResumeLandingVoice(_landWater, _landWaterGain);
                    ResumeLandingVoice(_landPaving, _landPavingGain);
                    _stepsPaused = false;
                    void ResumeLandingVoice(SoundEffectInstance voice, float gain)
                    {
                        if (voice == null || voice.State == SoundState.Stopped) return;
                        voice.Volume = gain * nextVolume;
                        if (voice.State == SoundState.Paused) voice.Resume();
                    }
                }
            }
            if (_transientsPaused || nextVolume != _volume)
            {
                if (nextVolume <= 0.001f) StopTransients();
                else
                {
                    foreach (var (_, voice, gain) in _transients)
                    {
                        if (voice.State == SoundState.Stopped) continue;
                        voice.Volume = gain * nextVolume;
                        if (_transientsPaused && voice.State == SoundState.Paused) voice.Resume();
                    }
                    _transientsPaused = false;
                }
            }
            _volume = nextVolume;
            if (_volume <= 0.001f) _receiverReplyDelay = _cellTravelDelay = 0f;
            _listenerFeet = feet;
            _listenerProps = props;
            _listenerRight = terrain == null ? Vector3.Zero : listenerRight;
            if (_routeCue != null)
            {
                SoundState state = _routeCue.State;
                // Muting spends a one-shot, including one paused at the mute edge.
                if (state == SoundState.Stopped || _volume <= 0.001f)
                    ReleaseRouteCue();
                else
                {
                    if (_routeWidth > 0f) UpdateRouteBearing();
                    float gain = RouteGain;
                    if (_routeCue.Volume != gain)
                        _routeCue.Volume = gain;
                    if (state == SoundState.Paused)
                        _routeCue.Resume();
                }
            }
            UpdateChute(terrain, feet, listenerRight);
            bool rainAudible = storm && _volume > 0.001f;
            if (_thunderRoll != null)
            {
                SoundState rollState = _thunderRoll.State;
                if (!rainAudible || rollState == SoundState.Stopped)
                    ReleaseThunderRoll();
                else
                {
                    float rollPan = ThunderPan(_listenerRight);
                    if (_thunderRoll.Pan != rollPan) _thunderRoll.Pan = rollPan;
                    float rollGain = ThunderGain(props, feet, rollPan);
                    if (_thunderRoll.Volume != rollGain)
                        _thunderRoll.Volume = rollGain;
                    if (rollState == SoundState.Paused)
                        _thunderRoll.Resume();
                }
            }
            // Leave a fresh rain loop, ordinary pause/resume and SFX-slider
            // changes alone. Dry weather is silent immediately; entering rain
            // again retains both loop positions and brings them back together.
            if (!storm && _showerReturn > 0f && _rain.State != SoundState.Stopped) _showerReturn = 0f;
            if (rainAudible && _showerReturn < 1f)
                _showerReturn = MathF.Min(1f, _showerReturn + dt / 0.15f);
            float returnGain = _showerReturn * _showerReturn * (3f - 2f * _showerReturn);
            float roofGain = 0f, roofPan = 0f;
            if (rainAudible)
            {
                float gain = _volume * 0.31f;
                if (props != null)
                {
                    // The open-sided arches cut the direct hiss, not the storm beyond.
                    // Use the same authored stone bounds that shelter the visible rain;
                    // the continuous loop and the independent thunder/chute do not restart.
                    var shore = props.ShoreRainLintel;
                    var temple = props.TempleRainLintel;
                    float shoreCover = RainShelter(shore, feet), templeCover = RainShelter(temple, feet);
                    float shelter = MathF.Max(shoreCover, templeCover);
                    // The taps are overhead, but direct rain is cut in the lee of
                    // the stone. In a crosswind these are not the same footprint.
                    float directCover = MathF.Max(DirectRainShelter(shore, feet, time),
                        DirectRainShelter(temple, feet, time));
                    gain *= 1f - 0.43f * directCover;
                    roofGain = 0.28f * shelter * _volume;
                    if (roofGain > 0f && listenerRight != Vector3.Zero)
                    {
                        // The roof is a broad overhead source, not a click fixed to
                        // a headphone. At either lip, lean gently toward the stone;
                        // directly underneath its centre the patter stays centred.
                        var roof = shoreCover >= templeCover ? shore : temple;
                        Vector3 offset = (roof.Min + roof.Max) * 0.5f - feet;
                        offset.Y = roof.Max.Y - feet.Y - Core.AetherfallState.EyeHeight;
                        roofPan = 0.46f * Math.Clamp(Vector3.Dot(offset, listenerRight)
                            / MathF.Max(2f, offset.Length()), -1f, 1f);
                    }
                }
                // Match CanyonStorm's 1.8 rad/s crosswind and keep the former
                // mean/depth. Only the direct hiss belongs to the gust; neither
                // the stone overhead nor thunder should breathe with this bed.
                gain *= 1f + (0.16f / 0.79f) * MathF.Sin(time * 1.8f);
                gain *= returnGain;
                // Keep the shelter strength on a mono speaker independent of head yaw.
                // Only the near/far balance should change when turning under stone.
                roofGain *= returnGain / (1f - 0.5f * MathF.Abs(roofPan));
                if (_rain.Volume != gain) _rain.Volume = gain;
                if (_rain.State == SoundState.Stopped)
                    _rain.Play();
                else if (_rain.State == SoundState.Paused)
                    _rain.Resume();
            }
            else if (_rain.State == SoundState.Playing)
            {
                _rain.Pause();
            }

            // Under the same stone that cuts the hiss, individual drops become
            // audible overhead. Keep their phase across either lip of the arch.
            if (roofGain > 0f)
            {
                if (_roofRain == null)
                {
                    _roofDrops = CreateEffect(Samples.RoofDrops);
                    _roofRain = _roofDrops.CreateInstance();
                    _roofRain.IsLooped = true;
                }
                if (_roofRain.Pan != roofPan) _roofRain.Pan = roofPan;
                if (_roofRain.Volume != roofGain) _roofRain.Volume = roofGain;
                if (_roofRain.State == SoundState.Stopped) _roofRain.Play();
                else if (_roofRain.State == SoundState.Paused) _roofRain.Resume();
            }
            else if (_roofRain?.State == SoundState.Playing) _roofRain.Pause();

            // A thunder roll belongs to one strike. Spend its deadline even in
            // dry or muted weather, so enabling rain/sound cannot replay it late.
            // Sound travels for 0.7 s after the first fork. A reset, dry
            // interval or mute during that flight spends this report, not the
            // next storm's. Pause freezes world time and deliberately retains it.
            if (time >= 5.2f + 17f * _thunderCycle)
            {
                _lastWeatherStrike = (int)MathF.Floor((time - 5.2f) / 17f);
                if (!rainAudible) _thunderCycle = Math.Max(_thunderCycle, _lastWeatherStrike + 1);
            }
            int cycle = (int)MathF.Floor((time - 5.9f) / 17f);
            if (time >= 5.9f && cycle >= _thunderCycle)
            {
                _thunderCycle = cycle + 1;
                if (rainAudible)
                {
                    ReleaseThunderRoll();
                    // First visible fork is at 5.2 + 17n. Latch the strike,
                    // not today's moving cloud or a delayed poll of its sound.
                    _strikeBearing = Rendering.TwilightSkyRenderer.LightningBearing(5.2f + 17f * cycle);
                    _strikeDirection = Rendering.TwilightSkyRenderer.LightningDirection(5.2f + 17f * cycle);
                    _thunderRoll = _thunder.CreateInstance();
                    float rollPan = ThunderPan(_listenerRight);
                    _thunderRoll.Volume = ThunderGain(props, feet, rollPan);
                    _thunderRoll.Pitch = (_variation.NextSingle() * 2f - 1f) * 0.08f;
                    _thunderRoll.Pan = rollPan;
                    _thunderRoll.Play();
                }
            }

            // A landing is itself a foot plant. Carrying the pre-jump stride
            // through it can strike the same ground twice before another step.
            if (UpdateLanding(dt, grounded, terrain, feet, onRock))
                _stepDistance = 0f;
            else if (grounded && speed > 1.1f)
            {
                _stepDistance += speed * dt;
                const float stepDistance = 2.12f;
                if (_stepDistance >= stepDistance)
                {
                    _stepDistance -= stepDistance;
                    float gain = 0.25f + MathF.Min(speed, 11f) * 0.023f;
                    // Sample only on a grounded stride. Real support height (including
                    // rocks) and the visible water triangles decide which surface we hear.
                    float wet = _volume > 0.001f ? FootImmersion(terrain, feet) : 0f;
                    // A footfall belongs to the body, not the compass. Keep one gait
                    // across surfaces and silent strides; both layers of a wet plant
                    // come from the same foot. Two-foot landings stay centered.
                    float pan = terrain != null && listenerRight != Vector3.Zero
                        ? (_rightFootNext ? 0.14f : -0.14f) : 0f;
                    _rightFootNext = !_rightFootNext;
                    // FNA leaves the near channel at unity and scales the far
                    // channel by 1-|pan|. Keep their sum for a mono downmix.
                    gain /= 1f - 0.5f * MathF.Abs(pan);
                    if (wet == 0f) PlayDryStep(gain, _volume > 0.001f && terrain != null && (onRock || OnDryPaving(feet)), pan);
                    else PlayWetStep(gain, wet, pan);
                }
            }
        }

        // An open arch does not silence the storm. Only soften the roll when
        // the masonry actually crosses the ray from this ear to the latched flash.
        // A broad shoulder lets a listener walk out of that acoustic shadow.
        private float ThunderGain(CanyonPropsBuilder props, Vector3 feet, float pan)
        {
            float gain = 0.61f * _volume;
            // The skyline fixes the strike, and the lintel sets the shadow; a turn
            // alone should change neither range nor cover. Leave legacy pan untouched.
            if (_listenerRight != Vector3.Zero) gain /= 1f - 0.5f * MathF.Abs(pan);
            if (props == null || _strikeDirection.Y <= 0f) return gain;
            float Shadow(BoundingBox roof)
            {
                float earY = feet.Y + Core.AetherfallState.EyeHeight;
                if (roof.Min.Y <= earY || roof.Max.X <= roof.Min.X) return 0f;
                float t = ((roof.Min.Y + roof.Max.Y) * 0.5f - earY) / _strikeDirection.Y;
                return RainShelter(roof, new Vector3(feet.X + _strikeDirection.X * t,
                    feet.Y, feet.Z + _strikeDirection.Z * t));
            }
            float shadow = MathF.Max(Shadow(props.ShoreRainLintel), Shadow(props.TempleRainLintel));
            return gain * (1f - 0.28f * shadow);
        }

        // Keep the old stereo width and legacy no-axis fallback. Turning the
        // head during a roll moves the remembered strike, not the listener.
        private float ThunderPan(Vector3 right) =>
            right == Vector3.Zero ? -0.16f :
            Math.Clamp(0.23729389f * Vector3.Dot(_strikeBearing, right), -1f, 1f);

        private static byte[] CreateRoofDrops()
        {
            // Independent of both the four-second rain bed and gameplay RNG. Sum the
            // short, irregular taps on a circle so the loop has no cut or silent seam.
            const int frames = Rate * 371 / 100;
            var bed = new float[frames];
            var rng = new Random(52391);
            for (int drop = 0; drop < 38; ++drop)
            {
                int onset = rng.Next(frames);
                float pitch = 560f + 490f * rng.NextSingle();
                float gain = 0.30f + 0.45f * rng.NextSingle();
                for (int j = 0; j < Rate * 7 / 100; ++j)
                {
                    float t = j / (float)Rate;
                    float edge = MathF.Min(1f, MathF.Min(t / 0.0018f, (0.07f - t) / 0.012f));
                    float phase = MathF.Tau * pitch * t;
                    float body = MathF.Exp(-t * 104f) * (0.58f * MathF.Sin(phase)
                        + 0.24f * MathF.Sin(phase * 1.73f));
                    float spray = (rng.NextSingle() * 2f - 1f) * 0.25f * MathF.Exp(-t * 235f);
                    bed[(onset + j) % frames] += gain * edge * (body + spray);
                }
            }
            byte[] pcm = new byte[2 * frames];
            for (int i = 0; i < frames; ++i)
            {
                short sample = (short)(short.MaxValue * Math.Clamp(bed[i], -0.93f, 0.93f));
                pcm[2 * i] = (byte)sample;
                pcm[2 * i + 1] = (byte)(sample >> 8);
            }
            return pcm;
        }

        private static float DirectRainShelter(BoundingBox roof, Vector3 feet, float time)
        {
            // Trace the middle of the visible 13–19 m/s drop band from the ear
            // back to the roof top. Use the integrated gust, not current wind
            // times flight time. RainShelter softens the distribution at the lips.
            float earY = feet.Y + Core.AetherfallState.EyeHeight;
            if (earY >= roof.Min.Y || roof.Max.X <= roof.Min.X) return 0f;
            float age = (roof.Max.Y - earY) / 16f;
            float z = feet.Z - .75f * age;
            if (z <= roof.Min.Z || z >= roof.Max.Z ||
                feet.X <= roof.Min.X + 1.7f * age || feet.X >= roof.Max.X + 4.5f * age) return 0f;
            float phase = time * 1.8f;
            feet.X -= 3.1f * age + (1.4f / 1.8f) * (MathF.Cos(phase - age * 1.8f) - MathF.Cos(phase));
            feet.Z = z;
            return RainShelter(roof, feet);
        }

        private static float RainShelter(BoundingBox roof, Vector3 feet)
        {
            // Signed distance inside the projected eave, and vertically below
            // the soffit at ear height. The smooth shoulders keep a slow walk
            // or a jump past the edge from switching the mix in a single step.
            float inset = MathF.Min(MathF.Min(feet.X - roof.Min.X, roof.Max.X - feet.X),
                MathF.Min(feet.Z - roof.Min.Z, roof.Max.Z - feet.Z));
            if (inset <= 0f) return 0f; // Also excludes unbuilt (zero-width) bounds.
            float below = roof.Min.Y - (feet.Y + Core.AetherfallState.EyeHeight);
            float u = Math.Clamp(MathF.Min(inset / 1.10f, below / 0.85f), 0f, 1f);
            return u * u * (3f - 2f * u);
        }

        private static float FootImmersion(CanyonTerrain terrain, Vector3 feet)
        {
            if (terrain == null || !terrain.TryLakeSurfaceHeight(feet.X, feet.Z, out float surface))
                return 0f;
            float w = Math.Clamp((surface - feet.Y - 0.035f) / 0.24f, 0f, 1f);
            return w * w * (3f - 2f * w);
        }

        private bool UpdateLanding(float dt, bool grounded, CanyonTerrain terrain, Vector3 feet, bool onRock)
        {
            // Legacy callers don't supply a physical floor; don't infer one from zeroes.
            if (terrain == null) { _sawSupport = _splashedInAir = _aboveLakeLast = false; _airTime = 0f; return false; }
            if (!grounded)
            {
                if (_sawSupport)
                {
                    _airTime += dt;
                    _peakFeet = MathF.Max(_peakFeet, feet.Y);
                    // A lake has a surface and a lower walking floor. Sound the
                    // first downward crossing of the drawn triangles, not the
                    // later foot plant on the submerged ground.
                    if (!_splashedInAir && terrain.TryLakeSurfaceHeight(feet.X, feet.Z, out float now))
                    {
                        if (_aboveLakeLast && _airTime >= 0.15f && _previousFeetY > feet.Y &&
                            _peakFeet - feet.Y > 0.16f && feet.Y <= now)
                        {
                            _splashedInAir = true; // A muted crossing is spent, too.
                            if (_volume > 0.001f)
                            {
                                _landWaterGain = 0.26f + 0.38f * Math.Clamp((_peakFeet - now - 0.55f) / 2.15f, 0f, 1f);
                                Strike(ref _landWater, _splash, _landWaterGain, -0.18f);
                            }
                        }
                        _aboveLakeLast = feet.Y > now;
                    }
                    else _aboveLakeLast = false;
                }
                _previousFeetY = feet.Y;
                return false;
            }
            float drop = _peakFeet - feet.Y;
            bool planted = _sawSupport && _airTime >= 0.15f && drop > 0.55f;
            if (planted && _volume > 0.001f)
            {
                float gain = 0.26f + 0.38f * Math.Clamp((drop - 0.55f) / 2.15f, 0f, 1f);
                float wet = FootImmersion(terrain, feet);
                _landSoleGain = gain * MathF.Sqrt(1f - wet);
                if (!_splashedInAir) _landWaterGain = gain * MathF.Sqrt(wet);
                // A shoe dropping from a ledge has a longer, lower body than a
                // curb hop. Keep the stone ring and splash at
                // their authored pitches; only the underlying thump gains weight.
                float weight = Math.Clamp((drop - 0.85f) / 1.65f, 0f, 1f);
                float bodyPitch = -0.34f * weight * (2f - weight);
                Strike(ref _landSole, _landingBody, _landSoleGain, bodyPitch);
                // Under a stone lintel the heavy plant should occupy the same space
                // as ordinary footfalls. Reflect only the dry body, not the close
                // paving click or splashes. Open ground keeps its original mix.
                if (wet == 0f && _listenerProps != null)
                {
                    float shore = RainShelter(_listenerProps.ShoreRainLintel, feet);
                    float temple = RainShelter(_listenerProps.TempleRainLintel, feet);
                    float cover = MathF.Max(shore, temple);
                    if (cover > 0f)
                    {
                        SoundEffect reflection = shore >= temple
                            ? (_shoreLandingReturn ??= CreateEffect(Samples.ShoreLandingReturn))
                            : (_templeLandingReturn ??= CreateEffect(Samples.TempleLandingReturn));
                        Play(reflection, gain * .42f * cover, 0f, fixedPitch: bodyPitch);
                    }
                }
                if (!_splashedInAir) Strike(ref _landWater, _splash, _landWaterGain, -0.18f);
                // Dry sandstone carries the same heel strike as the dressed terrace.
                // Keep the low impact body and leave submerged contacts alone.
                _landPavingGain = wet == 0f && (onRock || OnDryPaving(feet)) ? gain * 0.49f : 0f;
                Strike(ref _landPaving, _pavedStep, _landPavingGain, -0.13f);
            }
            _sawSupport = true;
            _splashedInAir = _aboveLakeLast = false;
            _previousFeetY = feet.Y;
            _peakFeet = feet.Y;
            _airTime = 0f;
            return planted;

            void Strike(ref SoundEffectInstance voice, SoundEffect effect, float gain, float pitch)
            {
                if (voice != null && voice.State != SoundState.Stopped) voice.Stop();
                if (gain <= 0f) return;
                voice ??= effect.CreateInstance();
                voice.Volume = _volume * gain;
                voice.Pitch = pitch;
                voice.Play();
            }
        }

        // A second part of the same watercourse is audible above the lake: the
        // narrow sheet running over the eastern bedrock. Place the lobe on the
        // rendered centreline, not on the bank or at the water level below it.
        private static readonly Vector3 UpperRapids = UpperRapidsPosition();
        private static Vector3 UpperRapidsPosition()
        {
            const float x = 29.5f, t = (36f - x) / 26f;
            float z = -6f + 2f * t + 0.38f * MathF.Sin(MathF.Tau * t);
            return new(x, CanyonTerrain.SampleRenderedHeight(x, z) + 0.036f, z);
        }

        private void UpdateChute(CanyonTerrain terrain, Vector3 feet, Vector3 listenerRight)
        {
            var toInlet = new Vector3(feet.X - 14.5f, feet.Y + Core.AetherfallState.EyeHeight - CanyonTerrain.WaterLevel, feet.Z + 4.7f);
            var toRapids = feet - UpperRapids;
            toRapids.Y += Core.AetherfallState.EyeHeight;
            const float near = 4f, far = 26f, upperNear = 2.4f, upperFar = 13.5f;
            float squared = toInlet.LengthSquared(), upperSquared = toRapids.LengthSquared();
            if (terrain == null || _volume <= 0.001f || !(squared < far * far || upperSquared < upperFar * upperFar))
            {
                if (_chuteLoop != null && _chuteLoop.State != SoundState.Stopped) _chuteLoop.Stop();
                return;
            }
            float distance = MathF.Sqrt(squared);
            float t = Math.Clamp((far - distance) / (far - near), 0f, 1f);
            float gain = _volume * 0.38f * t * t * (3f - 2f * t);
            float pan = 0.64f * Math.Clamp(-Vector3.Dot(toInlet, listenerRight) / MathF.Max(near, distance), -1f, 1f);
            float pitch = 0f;
            if (upperSquared < upperFar * upperFar)
            {
                float d = MathF.Sqrt(upperSquared);
                float u = Math.Clamp((upperFar - d) / (upperFar - upperNear), 0f, 1f);
                float upper = _volume * 0.32f * u * u * (3f - 2f * u);
                float upperPan = 0.64f * Math.Clamp(-Vector3.Dot(toRapids, listenerRight) / MathF.Max(upperNear, d), -1f, 1f);
                // One continuous wash, not two phase-locked copies. Local power
                // sets its apparent direction, and the mouth's old peak caps it.
                float mouthPower = gain * gain, upperPower = upper * upper;
                float total = mouthPower + upperPower;
                if (total > 0f)
                {
                    pan = (pan * mouthPower + upperPan * upperPower) / total;
                    // The shallow sheet on rock has a brighter hiss than the deep
                    // plunge pool. Blend by the same two local powers as the bearing;
                    // keep the mouth's original timbre and the same running voice.
                    pitch = 0.28f * (upperPower / total);
                }
                float maximum = _volume * 0.38f;
                gain = MathF.Sqrt(mouthPower + upperPower * (1f - mouthPower / (maximum * maximum)));
            }
            // The chute is one two-lobed body of water. FNA's pan keeps the near
            // channel at unity and lowers the far one; a turn in place should not
            // also move the waterfall away on a mono speaker. Normalize after
            // blending the bearings so opposing lobes still meet in the centre.
            gain /= 1f - 0.5f * MathF.Abs(pan);
            if (_chuteLoop == null)
            {
                byte[] pcm = Samples.Chute.Value;
                _chute = new SoundEffect(pcm, 0, pcm.Length, Rate, AudioChannels.Mono, RainJoin, pcm.Length / 2 - RainJoin);
                _chuteLoop = _chute.CreateInstance();
                _chuteLoop.IsLooped = true;
            }
            if (_chuteLoop.Pan != pan) _chuteLoop.Pan = pan;
            if (_chuteLoop.Pitch != pitch) _chuteLoop.Pitch = pitch;
            if (_chuteLoop.Volume != gain) _chuteLoop.Volume = gain;
            if (_chuteLoop.State == SoundState.Stopped) _chuteLoop.Play();
            else if (_chuteLoop.State == SoundState.Paused) _chuteLoop.Resume();
        }

        // The five flush dressed treads under the north arch sit on the walking
        // ground mesh; they are not separate rock colliders. Resolve the rotated
        // footprint only at a dry foot plant, not for the gaps or the whole arch.
        private bool OnShoreFlags(Vector3 feet)
        {
            if (_listenerProps == null) return false;
            BoundingBox lintel = _listenerProps.ShoreRainLintel;
            if (lintel.Max.Z <= lintel.Min.Z) return false; // no built crossing
            float centre = (lintel.Min.Z + lintel.Max.Z) * 0.5f;
            float along = feet.Z - centre;
            if (MathF.Abs(along) > 5.7f) return false;
            int slot = (int)MathF.Round(along / 2.4f);
            if (Math.Abs(slot) > 2) return false;
            float z = centre + 2.4f * slot;
            float dz = feet.Z - z, dx = feet.X - 14f * MathF.Sin(z * 0.028f);
            (float sin, float cos) = MathF.SinCos(0.04f * slot);
            return MathF.Abs(dx * cos - dz * sin) <= (slot == 0 ? 2.2f : 1.6f) &&
                MathF.Abs(dx * sin + dz * cos) <= 0.675f &&
                MathF.Abs(feet.Y - CanyonTerrain.SampleRenderedHeight(feet.X, feet.Z)) <= 0.015f;
        }

        private bool OnDryPaving(Vector3 feet)
        {
            if (OnSanctuaryPaving(feet) || OnShoreFlags(feet)) return true;
            // Six survey flags in three pairs, not one continuous stone path.
            // As at the shore, the actual support under the flush treads is terrain.
            float row = feet.Z - CanyonPropsBuilder.WaypointCenterXZ.Z;
            if (MathF.Abs(row) > 4.125f || _listenerProps == null || _listenerProps.SunspireContacts.Count == 0)
                return false;
            float z = CanyonPropsBuilder.WaypointCenterXZ.Z + 3.5f * MathF.Round(row / 3.5f);
            if (MathF.Abs(feet.Z - z) > 0.625f) return false;
            float pathX = 14f * MathF.Sin(z * 0.028f);
            float centreX = pathX + (feet.X < pathX ? -1.15f : 1.15f);
            return feet.X >= centreX - 0.925f && feet.X <= centreX + 0.925f &&
                MathF.Abs(feet.Y - CanyonTerrain.SampleRenderedHeight(feet.X, feet.Z)) <= 0.015f;
        }

        private static bool OnSanctuaryPaving(Vector3 feet)
        {
            // The flat terrace and its inner ramp are dressed stone. Leave the
            // partly buried outer skirt, props above the paving, and earth alone.
            float dx = MathF.Abs(feet.X), dz = MathF.Abs(feet.Z - CanyonTerrain.DaisZ);
            const float edge = CanyonTerrain.DaisLowerTop * 0.9238795325f; // cos(pi/8)
            if (MathF.Max(dx, dz) > edge || (dx + dz) * 0.7071067812f > edge) return false;
            return MathF.Abs(feet.Y - CanyonTerrain.SampleRenderedHeight(feet.X, feet.Z)) <= 0.015f;
        }

        private void PlayDryStep(float gain, bool paved, float pan)
        {
            if (_volume <= 0.001f) return;
            int slot = _nextDrySole + (paved ? 2 : 0);
            var voice = _drySoles[slot].Voice ?? (paved ? _pavedStep : _step).CreateInstance();
            if (voice.State != SoundState.Stopped) voice.Stop();
            _drySoles[slot] = (voice, gain);
            _nextDrySole ^= 1;
            voice.Volume = gain * _volume;
            voice.Pan = pan;
            voice.Pitch = (_variation.NextSingle() * 2f - 1f) * 0.19f;
            voice.Play();
            if (_listenerProps != null)
            {
                float shore = RainShelter(_listenerProps.ShoreRainLintel, _listenerFeet);
                float temple = RainShelter(_listenerProps.TempleRainLintel, _listenerFeet);
                float cover = MathF.Max(shore, temple);
                if (cover > 0f)
                {
                    SoundEffect reflection = shore >= temple
                        ? (_shoreSoleReturn ??= CreateEffect(Samples.ShoreSoleReturn))
                        : (_templeSoleReturn ??= CreateEffect(Samples.TempleSoleReturn));
                    // The body alternates feet, but the broad return is overhead.
                    // Undo the direct sole's pan compensation for this centered tap.
                    Play(reflection, gain * (1f - .5f * MathF.Abs(pan)) * .42f * cover,
                        0f, fixedPitch: voice.Pitch);
                }
            }
        }

        private void StopFootsteps()
        {
            _stepsPaused = false;
            foreach (var (voice, _) in _drySoles)
                if (voice != null && voice.State != SoundState.Stopped) voice.Stop();
            StopWetStep();
            if (_landSole != null && _landSole.State != SoundState.Stopped) _landSole.Stop();
            if (_landWater != null && _landWater.State != SoundState.Stopped) _landWater.Stop();
            if (_landPaving != null && _landPaving.State != SoundState.Stopped) _landPaving.Stop();
        }

        private void StopWetStep()
        {
            if (_wetSplash != null && _wetSplash.State != SoundState.Stopped) _wetSplash.Stop();
            if (_wetSole != null && _wetSole.State != SoundState.Stopped) _wetSole.Stop();
        }

        private void PlayWetStep(float gain, float wet, float pan)
        {
            _wetSole ??= _step.CreateInstance();
            _wetSplash ??= _splash.CreateInstance();
            StopWetStep();
            // One pitch draw per audible footfall, just as on dry ground.
            float pitch = (_variation.NextSingle() * 2f - 1f) * 0.19f;
            // The original sole and splash have unrelated phases. An equal-power
            // transition avoids a quiet notch halfway across the waterline.
            _wetSoleGain = gain * MathF.Sqrt(1f - wet);
            _wetSplashGain = gain * MathF.Sqrt(wet);
            if (_wetSoleGain > 0f)
            {
                _wetSole.Volume = _volume * _wetSoleGain;
                _wetSole.Pan = pan;
                _wetSole.Pitch = pitch;
                _wetSole.Play();
            }
            _wetSplash.Volume = _volume * _wetSplashGain;
            _wetSplash.Pan = pan;
            _wetSplash.Pitch = pitch;
            _wetSplash.Play();
        }

        internal void Score(float dt, float musicVolume, CanyonOpeningPhase phase, int wave, bool ended, bool templeCleared = false)
        {
            if (_duskLoop == null) return;
            // The initial latch is simultaneous with an empty-cell shot. Let the
            // actual removal read over its tail, inside the viewmodel's 0.16–0.40
            // reload interval (184–460 ms). Score advances only on active game ticks.
            if (ended) _cellTravelDelay = 0f;
            else if (_cellTravelDelay > 0f)
            {
                _cellTravelDelay = MathF.Max(0f, _cellTravelDelay - dt);
                if (_cellTravelDelay == 0f) Play(_cellTravel, 0.33f, 0f);
            }
            // The last live direction can still be ringing when the player falls.
            // Give it a short release instead of continuing to announce a lost route.
            // A successful transmission owns its own complete ending.
            // Successful uplinks always have a cleared temple. Consume the live-to-
            // defeated edge even on mute; loading an ended state is not a fresh hit.
            if (_heardLiveRun && ended && !templeCleared)
                Play(_suitPowerDown, 0.34f, 0f);
            _heardLiveRun = !ended;
            _routeEnded = ended;
            if (ended && _routeCue != null && !_victoryVoice)
            {
                _routeRelease = MathF.Max(0f, _routeRelease - dt / 0.12f);
                if (_routeRelease <= 0f) ReleaseRouteCue();
                else _routeCue.Volume = RouteGain;
            }
            // Wave 1 is already selected during the opening, so a wave-number
            // change cannot announce its actual start. Never cut off the gate bell
            // if a fast player crosses the threshold just after clearing the gate.
            bool atBasinEntrance = !ended && !templeCleared && phase == CanyonOpeningPhase.Basin && wave == 1;
            _basinArrivalPending = atBasinEntrance && _volume > 0.001f && (_basinArrivalPending || _heardAdvance);
            _heardAdvance = !ended && phase == CanyonOpeningPhase.Advance;
            if (_basinArrivalPending && (_routeCue == null || _routeCue.State == SoundState.Stopped))
            {
                PlayCenteredCue(_basinArrival, 0.48f);
                _basinArrivalPending = false;
            }
            // Announce only the observed transition from a live Temple encounter.
            // Loading an already-clear state, or unmuting later, is not a new handoff.
            bool atTemple = !ended && phase == CanyonOpeningPhase.Basin && wave == 3;
            bool awake = _heardLiveTemple && atTemple && templeCleared && _volume > 0.001f;
            if (awake)
            {
                PlayCenteredCue(_receiverWake, 0.47f);
                _receiverReplyDelay = 5f;
            }
            if (_receiverReplyDelay > 0f)
            {
                // Once the player has come within twice the 7m capture radius,
                // they have already found the site. Never chase a retreat or
                // queue a beep behind another cue. Score is not advanced on pause.
                float dx = _listenerFeet.X - _routeEmitter.X, dz = _listenerFeet.Z - _routeEmitter.Z;
                if (!atTemple || !templeCleared || _listenerRight == Vector3.Zero || dx * dx + dz * dz <= 14f * 14f)
                    _receiverReplyDelay = 0f;
                else if (!awake)
                {
                    _receiverReplyDelay = MathF.Max(0f, _receiverReplyDelay - dt);
                    if (_receiverReplyDelay == 0f && (_routeCue == null || _routeCue.State == SoundState.Stopped))
                        PlayCenteredCue(_receiverReply, 0.36f);
                }
            }
            _heardLiveTemple = atTemple && !templeCleared;
            // Release the pursuit stem once the last escort falls. The ambient bed only
            // ducks for an actual defeat or successful uplink, not while finding the receiver.
            float target = ended || templeCleared ? 0f : phase switch
            {
                CanyonOpeningPhase.Warning => 0.46f,
                CanyonOpeningPhase.Skirmish => 0.86f,
                CanyonOpeningPhase.Relay => 0.34f,
                CanyonOpeningPhase.Basin => 0.45f + 0.22f * (wave - 1),
                _ => 0f
            };
            _tension = MathHelper.Lerp(_tension, target, 1f - MathF.Exp(-dt * (target > _tension ? 2.1f : 1.2f)));
            float volume = Math.Clamp(musicVolume, 0f, 1f);
            // Let the end cue take the foreground over 0.3 s, not in one update.
            // Scale by the live music slider *after* the envelope so mute remains immediate.
            float duckStep = dt / 0.3f;
            _duskDuck = Math.Clamp(_duskDuck + (ended ? duckStep : -duckStep), 0f, 1f);
            _duskLoop.Volume = volume * MathHelper.Lerp(0.37f, 0.15f, _duskDuck);
            // Let the three-note sanctuary call read over the third wave's stronger
            // rhythmic stem. The dusk bed, foley and call itself stay at their
            // normal levels. Follow the live SFX slider; a spent or muted call
            // cannot open fresh space, and a superseding cue releases it smoothly.
            float room = atTemple && !templeCleared && _templeApproachVoice &&
                _routeCue?.State == SoundState.Playing ? _volume : 0f;
            // The warning's falling second strike and stone return overlap the
            // rising pursuit pulse. Leave space just beneath this sounding bell,
            // in proportion to its local level. A silent warning phase, a
            // clearance bell and a muted/finished voice need no such pocket.
            if (!ended && phase == CanyonOpeningPhase.Warning && _gateWarningVoice &&
                _routeCue?.State == SoundState.Playing)
                room = _volume * _gateBellRange;
            // The receiver powers up while the third-wave rhythm is still releasing.
            // Make space for its brief swell in that stem, not in the ambient bed
            // or the receiver itself. Remove pan compensation: a head turn should
            // place the call in stereo without making the music pump.
            if (atTemple && templeCleared && _receiverWakeVoice &&
                _routeCue?.State == SoundState.Playing)
                room = _volume * _worldCueGain * (1f - .5f * MathF.Abs(_routeCue.Pan));
            _scoreHeadroom = room > _scoreHeadroom
                ? MathF.Min(room, _scoreHeadroom + dt / 0.12f)
                : MathF.Max(room, _scoreHeadroom - dt / 0.25f);
            float pocket = _scoreHeadroom * _scoreHeadroom * (3f - 2f * _scoreHeadroom);
            _pursuitLoop.Volume = volume * _tension * 0.56f * (1f - 0.42f * pocket);
            if (_duskLoop.State == SoundState.Stopped) { _duskLoop.Play(); _pursuitLoop.Play(); }
            else if (_duskLoop.State == SoundState.Paused) { _duskLoop.Resume(); _pursuitLoop.Resume(); }
        }

        public void IncomingHit(bool health, float pan)
        {
            // Damage severity shouldn't depend on bearing when the device sums stereo to mono.
            // FNA leaves the near ear unchanged and attenuates the far ear by |pan|.
            pan = Math.Clamp(pan, -0.85f, 0.85f);
            float gain = (health ? 0.52f : 0.40f) / (1f - 0.5f * MathF.Abs(pan));
            Play(health ? _healthHit : _shield, gain, 0.04f, pan);
        }
        public void Gunshot()
        {
            if (_reportsPaused || _volume <= 0.001f) return;
            var voice = _reports[_nextReport] ??= _carbine.CreateInstance();
            _nextReport = (_nextReport + 1) % _reports.Length;
            // Very fast wall-clock replay can outrun the mixer, unlike normal fire cadence.
            if (voice.State != SoundState.Stopped) voice.Stop();
            voice.Volume = 0.76f * _volume;
            voice.Pitch = (_variation.NextSingle() * 2f - 1f) * 0.09f;
            voice.Play();
            if (_listenerProps != null)
            {
                // Coverage is from the stone itself, not the wind-shifted rain shadow.
                // Sample only at emission: walking out cannot erase a return in flight.
                float cover = MathF.Max(RainShelter(_listenerProps.TempleRainLintel, _listenerFeet),
                    RainShelter(_listenerProps.ShoreRainLintel, _listenerFeet));
                if (cover > 0f) Play(_soffitReturn, 0.40f * cover, 0f, fixedPitch: voice.Pitch);
            }
        }

        private void StopReports()
        {
            foreach (var voice in _reports)
                if (voice != null && voice.State != SoundState.Stopped)
                    voice.Stop();
            _reportsPaused = false;
        }
        public void Impact(bool metal) => Play(metal ? _metal : _stone, metal ? 0.40f : 0.21f, 0.15f);
        public void Reload()
        {
            PlayCellFoley(_mechanism, 0.47f, 0.19f);
            _cellTravelDelay = !_routeEnded && !_transientsPaused && _volume > 0.001f ? 0.225f : 0f;
        }
        public void SeatCell() { _cellTravelDelay = 0f; PlayCellFoley(_cellSeat, 0.42f, 0.12f); }
        public void CellReady() { _cellTravelDelay = 0f; PlayCellFoley(_cellReady, 0.34f, 0.035f); }
        // A reload started during transmission may finish after the victory card
        // appears. Keep its simulation and any already-ringing tail, but don't
        // strike another latch or ready chirp across the uplink fanfare.
        private void PlayCellFoley(SoundEffect sample, float gain, float variation)
        {
            if (!_routeEnded)
                Play(sample, gain, variation);
            else if (_volume > 0.001f && !_transientsPaused)
                _variation.NextSingle(); // Preserve the next run’s existing foley pitches.
        }
        public void GateSignal(bool secured) => PlayGateCue(secured ? _gateSecured : _gateWarning);
        public void JammerExposed() => PlayGateCue(_jammerExposed);

        // World-aware callers supply the just-exposed core from the live encounter.
        public void JammerExposed(Vector3 source) => PlayGateCue(_jammerExposed, source);

        private void PlayGateCue(SoundEffect sample, Vector3? source = null)
        {
            // The gate bell is a route cue, too: stop the warning on clearance and
            // let pause, reset and the live SFX slider own the ringing tail.
            if (_volume > 0.001f)
                _variation.NextSingle(); // Keep subsequent foley pitch choices unchanged.
            PlayCenteredCue(sample, 0.62f, source);
        }
        public void NorthernRampArrival() => PlayCenteredCue(_rampArrival, 0.57f);
        public void TempleApproach() => PlayCenteredCue(_templeApproach, 0.53f);
        public void ReceiverLinkLocked() => PlayCenteredCue(_receiverLocked, 0.39f);
        public void ReceiverLinkLost() => PlayCenteredCue(_receiverLost, 0.46f);
        public void TempleVictory() => PlayCenteredCue(_templeVictory, 0.66f);
        public void ScoutBolt(float distance, float pan)
        {
            // Distance sets the scout's level; a head turn must not also make it
            // sound farther away on a mono speaker. FNA reduces only the far ear.
            float rangeGain = 0.58f / (1f + distance * 0.075f);
            float gain = MathF.Min(1f, rangeGain / (1f - 0.5f * MathF.Abs(pan)));
            Play(_scoutBolt, gain, 0.08f, pan);
        }

        private void StopTransients()
        {
            foreach (var (_, voice, _) in _transients)
                if (voice.State != SoundState.Stopped) voice.Stop();
            _transientsPaused = false;
        }
        public void Pause()
        {
            if (!_transientsPaused)
            {
                foreach (var (_, voice, _) in _transients)
                    if (voice.State == SoundState.Playing) voice.Pause();
                _transientsPaused = true;
            }
            if (!_stepsPaused)
            {
                foreach (var (voice, _) in _drySoles)
                    if (voice?.State == SoundState.Playing) voice.Pause();
                if (_wetSole?.State == SoundState.Playing) _wetSole.Pause();
                if (_wetSplash?.State == SoundState.Playing) _wetSplash.Pause();
                if (_landSole?.State == SoundState.Playing) _landSole.Pause();
                if (_landWater?.State == SoundState.Playing) _landWater.Pause();
                if (_landPaving?.State == SoundState.Playing) _landPaving.Pause();
                _stepsPaused = true;
            }
            if (!_reportsPaused)
            {
                foreach (var voice in _reports)
                    if (voice?.State == SoundState.Playing) voice.Pause();
                _reportsPaused = true;
            }
            if (_thunderRoll?.State == SoundState.Playing)
                _thunderRoll.Pause();
            if (_chuteLoop?.State == SoundState.Playing) _chuteLoop.Pause();
            if (_routeCue?.State == SoundState.Playing)
                _routeCue.Pause();
            if (_duskLoop?.State == SoundState.Playing) _duskLoop.Pause();
            if (_pursuitLoop?.State == SoundState.Playing) _pursuitLoop.Pause();
            if (_rain.State == SoundState.Playing)
                _rain.Pause();
            if (_roofRain?.State == SoundState.Playing) _roofRain.Pause();
        }

        private void Play(SoundEffect sample, float gain, float variation, float pan = 0f, float? fixedPitch = null)
        {
            if (_volume <= 0.001f || _transientsPaused) return;
            int i = 0;
            // Native instances cannot change their underlying sample. Reuse a
            // stopped slot of this timbre, but never steal a sounding voice.
            while (i < _transients.Count && (!ReferenceEquals(_transients[i].Sample, sample)
                || _transients[i].Voice.State != SoundState.Stopped)) i++;
            var voice = i == _transients.Count ? sample.CreateInstance() : _transients[i].Voice;
            if (i == _transients.Count) _transients.Add((sample, voice, gain));
            else _transients[i] = (sample, voice, gain);
            voice.Volume = gain * _volume;
            // Fixed-pitch suit feedback must not advance the shared foley sequence.
            voice.Pitch = fixedPitch ?? (variation == 0f ? 0f : (_variation.NextSingle() * 2f - 1f) * variation);
            voice.Pan = pan;
            voice.Play();
        }

        private void PlayCenteredCue(SoundEffect sample, float gain, Vector3? source = null)
        {
            _receiverReplyDelay = 0f; // Any real route/hold transition supersedes a locating reply.
            bool victory = ReferenceEquals(sample, _templeVictory);
            if (_routeEnded && !victory) return;
            ReleaseRouteCue();
            if (_volume <= 0.001f) return;
            _routeRelease = 1f;
            _victoryVoice = victory;
            _templeApproachVoice = ReferenceEquals(sample, _templeApproach);
            _gateWarningVoice = ReferenceEquals(sample, _gateWarning);
            _receiverWakeVoice = ReferenceEquals(sample, _receiverWake);
            _routeCue = sample.CreateInstance();
            _routeCueGain = gain;
            if (source is Vector3 emitter && ReferenceEquals(sample, _jammerExposed))
            {
                _routeEmitter = emitter;
                _routeWidth = 0.52f;
                _levelBearing = true;
            }
            else if (ReferenceEquals(sample, _rampArrival))
            {
                // This low knock comes from the upper ramp, the second wave's
                // landmark. Unlike the basin and temple scores it guides a turn.
                // Use the same upper-ramp axis as the preceding HUD handoff.
                const float z = -53f;
                _routeEmitter = new Vector3(MathF.Sin(z * 0.028f) * 14f, 0f, z);
                _routeWidth = 0.48f;
                _levelBearing = true;
            }
            else if (ReferenceEquals(sample, _receiverWake) || ReferenceEquals(sample, _receiverReply))
            {
                _routeEmitter = CanyonPropsBuilder.UplinkReceiver;
                _routeWidth = 0.60f;
            }
            else if (ReferenceEquals(sample, _gateWarning) || ReferenceEquals(sample, _gateSecured))
            {
                // Both calls are the same gate bell, not a HUD acknowledgement.
                // Anchor the ringing tail between the gateposts at the induction sill.
                float z = CanyonApproach.TriggerZ;
                _routeEmitter = new Vector3(0f, CanyonTerrain.SampleRenderedHeight(0f, z) + 2f, z);
                _routeWidth = 0.44f;
                _gateBellVoice = true;
            }
            if (_routeWidth > 0f) UpdateRouteBearing();
            _routeCue.Volume = RouteGain;
            _routeCue.Play();
        }

        private void UpdateRouteBearing()
        {
            Vector3 offset = _routeEmitter - _listenerFeet;
            if (_levelBearing)
            {
                // The descending cradle and the ramp marker communicate horizontal
                // bearing, not range. Keep their mono level steady; near the source,
                // soften the left/right crossing instead of snapping between ears.
                offset.Y = 0f;
                float bearing = _routeWidth * Math.Clamp(Vector3.Dot(offset, _listenerRight)
                    / MathF.Max(4f, offset.Length()), -1f, 1f);
                if (_routeCue.Pan != bearing) _routeCue.Pan = bearing;
                // FNA attenuates the far ear; retain the original mono cue on phones.
                _worldCueGain = 1f / (1f - 0.5f * MathF.Abs(bearing));
                return;
            }
            offset.Y -= Core.AetherfallState.EyeHeight;
            // Soften near the socket and keep both ears live even when it sits
            // exactly to one side. A legacy listener without a right axis is centered.
            float distance = offset.Length();
            if (_gateBellVoice)
            {
                // The stone gate owns both bell calls. Leave the near strike intact,
                // then lose level along the approach without ever hiding the warning.
                // Old callers without a spatial listener retain the centered full mix.
                float t = _listenerRight == Vector3.Zero ? 0f : Math.Clamp((distance - 4f) / 26f, 0f, 1f);
                _worldCueGain = _gateBellRange = 1f - .62f * t * t * (3f - 2f * t);
            }
            else
            {
                // The forecourt receiver wakes and answers from its physical socket.
                // Give its call a sense of range outside the 7 m capture zone, but
                // keep a distant locator audible even at the far end of the basin.
                // Centered acquisition/loss acknowledgments never enter this path.
                float t = _listenerRight == Vector3.Zero ? 0f : Math.Clamp((distance - 7f) / 28f, 0f, 1f);
                _worldCueGain = 1f - 0.48f * t * t * (3f - 2f * t);
            }
            float pan = _routeWidth * Math.Clamp(Vector3.Dot(offset, _listenerRight)
                / MathF.Max(4f, distance), -1f, 1f);
            if (_routeCue.Pan != pan) _routeCue.Pan = pan;
            // Range is already in the authored gain. Preserve the bell and receiver
            // in a phone's mono fold-down while retaining the stereo bearing.
            // At full volume even the nearest side-on bell stays below unity.
            _worldCueGain /= 1f - 0.5f * MathF.Abs(pan);
        }

        private void ReleaseThunderRoll()
        {
            _thunderRoll?.Dispose();
            _thunderRoll = null;
        }

        private void ReleaseRouteCue()
        {
            _routeCue?.Dispose();
            _routeCue = null;
            _routeWidth = 0f;
            _gateBellVoice = _levelBearing = false;
            _worldCueGain = 1f;
            _templeApproachVoice = _gateWarningVoice = _receiverWakeVoice = false;
        }

        // A shower surrounds the listener; its broad bed should not collapse
        // onto the centered objective cues. Keep direct rain as the exact mid
        // and derive a quieter field from two decorrelated, short returns.
        // The extra RainJoin frames belong only to entry: wrap delayed reads
        // on the steady-state loop, never through the startup fade.
        private static byte[] WidenRainField(byte[] mono)
        {
            int frames = mono.Length / 2, period = frames - RainJoin;
            var stereo = new byte[4 * frames];
            for (int i = 0; i < frames; i++)
            {
                int mid = Read(i);
                float t = MathF.Min(1f, i / (float)RainJoin);
                float width = 0.28f * t * t * (3f - 2f * t);
                int side = (int)MathF.Round(width * (Tap(i - Rate * 13 / 1000) - Tap(i - Rate * 37 / 1000)));
                int room = Math.Min(short.MaxValue - mid, mid - short.MinValue);
                side = Math.Clamp(side, -room, room);
                Write(4 * i, mid + side);
                Write(4 * i + 2, mid - side);
            }
            return stereo;

            int Tap(int i) => Read(i < RainJoin ? i + period : i);
            int Read(int i) => (short)(mono[2 * i] | mono[2 * i + 1] << 8);
            void Write(int i, int v) { stereo[i] = (byte)v; stereo[i + 1] = (byte)(v >> 8); }
        }

        private static byte[] WidenRoom(byte[] mono, int early, int late, float width, int start = 0, int rise = 0)
        {
            int frames = mono.Length / 2;
            byte[] stereo = new byte[mono.Length * 2];
            for (int i = 0; i < frames; i++)
            {
                int mid = Read(i);
                float tail = Math.Clamp((frames - 1 - i) / (Rate * 0.18f), 0f, 1f);
                float gain = width * tail * tail * (3f - 2f * tail);
                if (rise > 0)
                {
                    float t = Math.Clamp((i - start) / (float)rise, 0f, 1f);
                    gain *= t * t * (3f - 2f * t);
                }
                int side = (int)MathF.Round((Read(i - early) - Read(i - late)) * gain);
                // Symmetric headroom preserves the mid even at integer saturation.
                int room = Math.Min(short.MaxValue - mid, mid - short.MinValue);
                side = Math.Clamp(side, -room, room);
                Write(i * 4, mid + side);
                Write(i * 4 + 2, mid - side);
            }
            return stereo;

            int Read(int i) => i < 0 ? 0 : (short)(mono[i * 2] | mono[i * 2 + 1] << 8);
            void Write(int i, int sample)
            {
                stereo[i] = (byte)sample;
                stereo[i + 1] = (byte)(sample >> 8);
            }
        }

        private static SoundEffect CreateDuskScore(byte[] pcm)
        {
            // The continuous bed starts partway through a waveform. Soften the
            // entrance from silence, never the recurring twelve-second seam.
            const int rate = 22050;
            int frames = pcm.Length / 2;
            int intro = Math.Min(rate / 100, frames);
            if (intro < 2)
                return new SoundEffect(pcm, rate, AudioChannels.Mono);
            byte[] playback = new byte[pcm.Length + intro * 2];
            Buffer.BlockCopy(pcm, 0, playback, 0, pcm.Length);
            // The unmodified head goes after the last sample. Looping back to
            // 'intro' therefore keeps every later sample and the full period.
            Buffer.BlockCopy(pcm, 0, playback, pcm.Length, intro * 2);
            for (int i = 0; i < intro; i++)
            {
                float t = i / (float)(intro - 1);
                float gain = t * t * (3f - 2f * t);
                int at = 2 * i;
                short sample = (short)(pcm[at] | pcm[at + 1] << 8);
                short value = (short)MathF.Round(sample * gain);
                playback[at] = (byte)value;
                playback[at + 1] = (byte)(value >> 8);
            }
            return new SoundEffect(playback, 0, playback.Length, rate, AudioChannels.Mono, intro, frames);
        }

        private static SoundEffect CreateEffect(Lazy<byte[]> pcm) =>
            new SoundEffect(pcm.Value, Rate, AudioChannels.Mono);

        private static byte[] CreatePcm(float duration, int? seed, Func<float, float, float, float> signal, int loopJoin = 0)
        {
            int count = (int)(Rate * duration);
            var buffer = new byte[(count + loopJoin) * 2];
            // Tonal cues do not consume noise; their first build skips the unused filter.
            Random random = seed.HasValue ? new Random(seed.Value) : null;
            float low = 0f;
            for (int i = 0; i < count + loopJoin; i++)
            {
                float time = i / (float)Rate;
                float noise = 0f;
                if (random != null)
                {
                    noise = random.NextSingle() * 2f - 1f;
                    low += (noise - low) * 0.12f;
                }
                float fade = loopJoin == 0 ? MathF.Min(MathF.Min(time, duration - time) * 650f, 1f)
                    : MathF.Min(time * 650f, 1f);
                float amplitude = signal(i >= count ? (i - count) / (float)Rate : time, noise, low) * fade;
                if (i >= count)
                {
                    // Continue the live noise/filter state across the four-second boundary,
                    // then join the original noise stream at full gain. Equal-power overlap
                    // avoids a level trough; the first ten milliseconds play only on entry.
                    int j = i - count, at = 2 * j;
                    float head = (short)(buffer[at] | buffer[at + 1] << 8) / (float)short.MaxValue;
                    float angle = (j + 1f) * (MathF.PI * 0.5f / loopJoin);
                    amplitude = amplitude * MathF.Cos(angle) + head * MathF.Sin(angle);
                }
                short value = (short)(short.MaxValue * Math.Clamp(amplitude, -0.93f, 0.93f));
                buffer[i * 2] = (byte)value;
                buffer[i * 2 + 1] = (byte)(value >> 8);
            }
            return buffer;
        }

        // Brief inharmonic overtones give way to the bell's clean fundamental.
        private static float GateStrike(float t, float hertz, float damping)
        {
            if (t <= 0f) return 0f;
            float phase = MathF.Tau * hertz * t;
            float attack = MathF.Min(1f, t * 240f);
            return attack * MathF.Exp(-damping * t) *
                (0.56f * MathF.Sin(phase) + MathF.Exp(-t * 14f) *
                (0.20f * MathF.Sin(phase * 2.01f) + 0.11f * MathF.Sin(phase * 2.71f)));
        }

        private static float RelayPing(float t)
        {
            const float length = 0.10f;
            if (t <= 0f || t >= length) return 0f;
            float envelope = MathF.Min(t / 0.010f, 1f) * MathF.Min((length - t) / 0.040f, 1f);
            float phase = MathF.Tau * 698.46f * t;
            return envelope * (0.28f * MathF.Sin(phase) + 0.035f * MathF.Sin(2f * phase));
        }

        private static float RelayCarriage(float t)
        {
            float age = t - 0.48f;
            if (age <= 0f) return 0f;
            if (t < 0.85f)
            {
                // Continuous phase under deceleration; the upper pair keeps the
                // motor audible on a small speaker without competing with the pings.
                float phase = MathF.Tau * age * (258f - 179f * age);
                float edge = MathF.Min(1f, MathF.Min(age / 0.035f, (0.85f - t) / 0.032f));
                return edge * edge * (3f - 2f * edge) * (1f - 1.1f * age) *
                    (0.12f * MathF.Sin(phase) + 0.053f * MathF.Sin(2f * phase)
                    + 0.025f * MathF.Sin(3f * phase));
            }
            // A brief, damped pair of bronze resonances as the carriage seats.
            float seat = t - 0.85f;
            float attack = MathF.Min(seat / 0.006f, 1f);
            return attack * MathF.Exp(-seat * 35f) *
                (0.21f * MathF.Sin(MathF.Tau * 196f * seat) + 0.13f * MathF.Sin(MathF.Tau * 501f * seat));
        }

        private static float LinkTone(float t, float frequency)
        {
            const float length = 0.093f;
            if (t <= 0f || t >= length) return 0f;
            float envelope = MathF.Min(t / 0.008f, 1f) * MathF.Min((length - t) / 0.034f, 1f);
            float phase = MathF.Tau * frequency * t;
            return envelope * (0.37f * MathF.Sin(phase) + 0.055f * MathF.Sin(phase * 2f));
        }

        // A short/long key at one pitch keeps the receiver distinct from the
        // descending lost-link fifth. Rounded edges avoid clicks on small speakers.
        private static float LinkPacket(float t)
        {
            if (t <= 0f || t >= 0.14f) return 0f;
            float age = t < 0.055f ? t : t - 0.055f;
            float span = t < 0.055f ? 0.034f : 0.085f;
            if (age >= span) return 0f;
            float edge = Math.Clamp(MathF.Min(age / 0.006f, (span - age) / 0.014f), 0f, 1f);
            float phase = MathF.Tau * 659.25f * age;
            return edge * edge * (3f - 2f * edge) *
                (0.21f * MathF.Sin(phase) + 0.045f * MathF.Sin(phase * 2f));
        }

        // The sky's second, weaker flash follows the first by 0.38 s. Give it
        // a softer, lower-mid reply inside the same delayed roll, not another
        // playback voice that can drift or survive a pause. Keep both ends of
        // this added phrase smooth and the long original decay untouched.
        private static float ThunderReturn(float t, float low)
        {
            float age = t - 0.38f;
            if (age <= 0f || age >= 1.05f) return 0f;
            float attack = MathF.Min(age / 0.065f, 1f);
            float release = MathF.Min((1.05f - age) / 0.22f, 1f);
            float envelope = attack * attack * (3f - 2f * attack)
                * release * release * (3f - 2f * release) * MathF.Exp(-age * 3.25f);
            float phase = MathF.Tau * (52f * age + 0.95f * (1f - MathF.Exp(-age * 11f)));
            return envelope * (0.16f * MathF.Sin(phase) + 0.18f * low);
        }

        private static float WaterBubble(float t, float frequency)
        {
            if (t <= 0f) return 0f;
            return MathF.Min(1f, t * 310f) * MathF.Exp(-t * 55f) *
                MathF.Sin(MathF.Tau * frequency * t * (1f + 3.5f * t));
        }

        private static float TempleTone(float t, float hertz, float damping)
        {
            if (t <= 0f) return 0f;
            float a = MathF.Min(1f, t * 19f);
            float attack = a * a * (3f - 2f * a);
            float phase = MathF.Tau * hertz * t;
            return attack * MathF.Exp(-damping * t) *
                (0.46f * MathF.Sin(phase) + MathF.Exp(-t * 4.1f) *
                    (0.13f * MathF.Sin(phase * 2f) + 0.065f * MathF.Sin(phase * 3.012f)));
        }

        // The two dry stone attacks sit above the low pursuit pulse. Leave the
        // ledge reflection dark: this is one pair of knocks, not a third signal.
        private static float RampKnockEdge(float age, float hertz)
        {
            const float span = 0.085f;
            if (age <= 0f || age >= span) return 0f;
            float ramp = MathF.Min(age / 0.004f, 1f);
            float tail = MathF.Min((span - age) / 0.022f, 1f);
            float env = ramp * ramp * (3f - 2f * ramp) * tail * tail * (3f - 2f * tail);
            float phase = MathF.Tau * hertz * age;
            return env * MathF.Exp(-age * 39f) * (0.175f * MathF.Sin(phase) + 0.047f * MathF.Sin(phase * 1.43f));
        }

        private static float RampStrike(float t, float hertz, float damping)
        {
            if (t <= 0f) return 0f;
            float a = MathF.Min(1f, t * 105f);
            float attack = a * a * (3f - 2f * a);
            float phase = MathF.Tau * hertz * t;
            return attack * MathF.Exp(-damping * t) *
                (0.48f * MathF.Sin(phase) + MathF.Exp(-16f * t) *
                    (0.19f * MathF.Sin(phase * 1.49f) + 0.11f * MathF.Sin(phase * 3.87f)));
        }

        private static float CueTail(float t, float duration)
        {
            float x = Math.Clamp((duration - t) * 4.5f, 0f, 1f);
            return x * x * (3f - 2f * x);
        }

        private static float Echo(float time, float delay, float decay) =>
            time < delay ? 0f : MathF.Exp(-(time - delay) * decay);

        public void Dispose()
        {
            ReleaseThunderRoll();
            ReleaseRouteCue();
            _duskLoop?.Dispose();
            _pursuitLoop?.Dispose();
            _duskScore?.Dispose();
            _pursuitScore?.Dispose();
            _chuteLoop?.Dispose();
            _chute?.Dispose();
            _roofRain?.Dispose();
            _roofDrops?.Dispose();
            _rain?.Dispose();
            foreach (var voice in _reports) voice?.Dispose();
            foreach (var (_, voice, _) in _transients) voice.Dispose();
            _transients.Clear();
            _carbine?.Dispose();
            _soffitReturn?.Dispose();
            _shoreSoleReturn?.Dispose();
            _templeSoleReturn?.Dispose();
            _shoreLandingReturn?.Dispose();
            _templeLandingReturn?.Dispose();
            _stone?.Dispose();
            _metal?.Dispose();
            _shield?.Dispose();
            _healthHit?.Dispose();
            _wetSole?.Dispose();
            _wetSplash?.Dispose();
            _landSole?.Dispose();
            _landWater?.Dispose();
            _landPaving?.Dispose();
            _landingBody?.Dispose();
            _splash?.Dispose();
            foreach (var (voice, _) in _drySoles) voice?.Dispose();
            _pavedStep?.Dispose();
            _step?.Dispose();
            _mechanism?.Dispose();
            _cellTravel?.Dispose();
            _cellSeat?.Dispose();
            _cellReady?.Dispose();
            _thunder?.Dispose();
            _weather?.Dispose();
            _gateWarning?.Dispose();
            _jammerExposed?.Dispose();
            _gateSecured?.Dispose();
            _scoutBolt?.Dispose();
            _suitPowerDown?.Dispose();
            _basinArrival?.Dispose();
            _rampArrival?.Dispose();
            _templeApproach?.Dispose();
            _templeVictory?.Dispose();
            _receiverWake?.Dispose();
            _receiverReply?.Dispose();
            _receiverLocked?.Dispose();
            _receiverLost?.Dispose();
        }
    }
}

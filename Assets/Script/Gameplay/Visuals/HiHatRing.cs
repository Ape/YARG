// pattern: Imperative Shell
using System;
using System.Collections.Generic;
using UnityEngine;
using YARG.Core.Chart;
using YARG.Core.Engine.Drums;
using YARG.Core.Logging;
using YARG.Gameplay.Player;
using YARG.Settings;

namespace YARG.Gameplay.Visuals
{
    /// <summary>Player-owned ringing tails, independent of pooled cymbal gems and scoring.</summary>
    public sealed class HiHatRing : MonoBehaviour
    {
        private readonly List<Vector3> _vertices = new();
        private readonly List<Vector2> _uv = new();
        private readonly List<Vector2> _fade = new();
        private readonly List<Vector2> _state = new();
        private readonly List<Vector4> _waves = new();
        private readonly List<Vector3> _envelopes = new();
        private readonly Dictionary<EliteHiHatSustain, int> _indices = new();
        private HiHatSustainExpansion[] _expansions = Array.Empty<HiHatSustainExpansion>();
        private HiHatSustainExpansion _carriedExpansion;
        private int[] _runEnds;
        private int[] _connectedStarts, _connectedEnds;
        private bool _roundedRings;
        private bool _connectSequential = true;
        private bool[] _pedalOrigins;
        private readonly List<double> _rows = new();
        private readonly List<double> _rowBeats = new();
        private readonly List<Color> _colors = new();
        private readonly List<int> _triangles = new();
        private DrumsEngine _engine;
        private readonly List<EliteHiHatSustain> _sustains = new();
        private readonly List<DrumNote> _notes = new();
        private List<HiHatStompCue> _stompCues = new();
        private int _firstStompCue;
        private float _fretWidth;
        private DrumNote _active;
        private bool _loggedHit, _loggedTail;

        public bool IsRinging => _active != null;
        private Mesh _mesh;
        private Material _material;
        private float _width, _headUV;
        private SyncTrack _sync;
        private Color _color;
        private Color _starPowerColor;
        private Color _splashColor;
        private Color _splashStarPowerColor;
        private bool[] _splash;

        private int _first;
        private double _lastTime = double.NegativeInfinity;
        private float _lastSpeed, _lastFarZ;
        private float _waitingOpacity = .28f, _heldOpacity = .33f;
        private float _waitingGlow = .35f, _heldGlow = .7f;
        private bool _appearanceApplied;

        public void Configure(DrumsEngine engine, List<DrumNote> notes, SyncTrack sync,
            float center, float width, float headCenter, float column, Color color, Color starPower,
            IReadOnlyList<EliteDrumNote> eliteNotes, uint rangeStart, uint rangeEnd, bool showSustains)
        {
            _engine = engine;
            _width = width;
            _fretWidth = column;
            _active = null;
            _notes.Clear();
            _sustains.Clear();
            if (showSustains)
            {
                foreach (var chord in notes)
                {
                    foreach (var note in chord.AllNotes)
                    {
                        if (note.HiHatSustain == null) continue;
                        _notes.Add(note);
                        _sustains.Add(note.HiHatSustain);
                    }
                }
            }
            _stompCues = HiHatStompCue.Build(eliteNotes, _sustains, sync.Resolution, rangeStart, rangeEnd, showSustains);
            YargLogger.LogInfo($"Hi-hats: {_sustains.Count} ringing intervals on {engine.GetType().Name}");
            _indices.Clear();
            if (_sustains.Count == 0 && _stompCues.Count == 0)
            {
                Clear();
                return;
            }
            _carriedExpansion = default;
            var sustains = _sustains;
            _runEnds = HiHatSustainExpansion.FindRunEnds(sustains);
            _expansions = new HiHatSustainExpansion[sustains.Count];
            _pedalOrigins = new bool[sustains.Count];
            _splash = new bool[sustains.Count];
            for (int i = 0; i < sustains.Count; i++)
            {
                _indices.Add(sustains[i], i);
                foreach (var generator in sustains[i].Generators)
                    _splash[i] |= generator.IsSplash;
                _pedalOrigins[i] = HiHatSustainExpansion.HasVisiblePedal(sustains[i]);
            }
            _connectedStarts = new int[sustains.Count];
            _connectedEnds = new int[sustains.Count];
            for (int i = 0; i < sustains.Count; i++)
            {
                // A new pedal strike starts its own ringing footprint.
                bool joinsPrevious = i > 0 && _runEnds[i - 1] >= i && !_pedalOrigins[i];
                _connectedStarts[i] = joinsPrevious ? _connectedStarts[i - 1] : i;
            }
            for (int i = sustains.Count - 1; i >= 0; i--)
                _connectedEnds[i] = i + 1 < sustains.Count && _connectedStarts[i + 1] == _connectedStarts[i]
                    ? _connectedEnds[i + 1] : i;
            SetColors(color, starPower);
            SetSplashColors(color, color);
            _first = 0;
            _firstStompCue = 0;
            _lastTime = double.NegativeInfinity;
            transform.localPosition = new Vector3(center, .012f, 0);
            if (_mesh == null) InitializeMesh();
            else _mesh.Clear();
            var settings = SettingsManager.Settings;
            ConfigureEnvelopes(sync, headCenter, settings.OneFretHiHatSustains.Value ? column : column * .25f, column);
            var range = _material.GetVector("_HeadRange");
            _headUV = (range.x + range.y) * .5f;
            _connectSequential = settings.ConnectSequentialOpenHats.Value;
            _roundedRings = settings.RoundedHiHatRings.Value;
            _material.SetFloat("_RoundedRings", _roundedRings ? 1f : 0f);
            _material.SetFloat("_StandingRings", settings.StandingHiHatRings.Value ? 1f : 0f);
            _material.SetFloat("_WavesPerQuarter", settings.HiHatWaveSubdivision.Value / 4f);
        }

        private void InitializeMesh()
        {
            var template = Resources.Load<Material>("HiHatSustain");
            if (template == null) throw new InvalidOperationException("Hi-hat sustain material is missing.");
            _material = new Material(template) { name = "Hi-hat sustain (player)" };
            _mesh = new Mesh { name = "Hi-hat ringing intervals" };
            _mesh.MarkDynamic();
            gameObject.AddComponent<MeshFilter>().sharedMesh = _mesh;
            gameObject.AddComponent<MeshRenderer>().sharedMaterial = _material;
            RefreshAppearance();
        }

        /// <summary>Head bounds are in the same player-local coordinates as the tail region.</summary>
        public void ConfigureEnvelopes(SyncTrack sync, float headCenter, float headWidth, float fretWidth)
        {
            if (sync == null || sync.Resolution == 0 || sync.Tempos.Count == 0)
                throw new ArgumentException("A timed sync track is required.", nameof(sync));
            if (!float.IsFinite(headCenter) || !float.IsFinite(headWidth) || headWidth <= 0)
                throw new ArgumentOutOfRangeException(nameof(headWidth));
            if (!float.IsFinite(fretWidth) || fretWidth <= 0)
                throw new ArgumentOutOfRangeException(nameof(fretWidth));
            _sync = sync;
            float relative = (headCenter - transform.localPosition.x) / _width + .5f;
            float half = headWidth / _width / 2;
            _material.SetVector("_HeadRange", new Vector4(Mathf.Clamp01(relative - half),
                Mathf.Clamp01(relative + half), _width, fretWidth));
        }

        public void Strike(DrumNote note)
        {
            if (note.OpenHiHat == null) return;
            _active = null;
            if (note.HiHatSustain == null || !_indices.TryGetValue(note.HiHatSustain, out int index)) return;
            _active = note;
            double time = _engine.CurrentTime;
            if (!_loggedHit)
            {
                _loggedHit = true;
                YargLogger.LogInfo($"Hi-hat sustain hit at {time:F3}, ends at {note.HiHatSustain.EndTime:F3}");
            }
            _carriedExpansion = HiHatSustainExpansion.Activate(_carriedExpansion, index, _connectSequential ? _connectedEnds[index] : _runEnds[index], time, _pedalOrigins[index]);
            _expansions[index] = _carriedExpansion;
        }

        public void Miss()
        {
            _active = null;
            _carriedExpansion = default;
        }

        private void Update() => RefreshAppearance();

        private void RefreshAppearance()
        {
            if (_material == null) return;
            var settings = SettingsManager.Settings;
            float waiting = Fraction(settings?.EliteHiHatWaitingOpacity.Value ?? 28, .28f, 1);
            float held = Fraction(settings?.EliteHiHatHeldOpacity.Value ?? 33, .33f, 1);
            float waitingGlow = Fraction(settings?.EliteHiHatWaitingGlow.Value ?? 35, .35f, 2);
            float heldGlow = Fraction(settings?.EliteHiHatHeldGlow.Value ?? 70, .7f, 2);
            bool opacityChanged = waiting != _waitingOpacity || held != _heldOpacity;
            if (_appearanceApplied && !opacityChanged && waitingGlow == _waitingGlow && heldGlow == _heldGlow) return;
            _waitingOpacity = waiting; _heldOpacity = held;
            _waitingGlow = waitingGlow; _heldGlow = heldGlow;
            _material.SetVector("_GlowLevels", new Vector4(waitingGlow, heldGlow, 0, 0));
            _appearanceApplied = true;
            // This component keeps updating while the gameplay loop is paused.
            if (opacityChanged && double.IsFinite(_lastTime) && _lastSpeed > 0) Render(_lastTime, _lastSpeed, _lastFarZ);
        }

        private static float Fraction(float percent, float fallback, float maximum)
        {
            return float.IsFinite(percent) ? Mathf.Clamp(percent * .01f, 0, maximum) : fallback;
        }

        public void SetSplashColors(Color normal, Color starPower)
        {
            _splashColor = SustainLine.GetBrighterColorIfTooDark(normal);
            _splashStarPowerColor = SustainLine.GetBrighterColorIfTooDark(starPower);
        }

        private Color RingColor(int index)
        {
            bool starPower = false;
            if (!((DrumsEngineParameters)_engine.BaseParameters).NoStarPowerOverlap || !_engine.EngineStats.IsStarPowerActive)
            {
                starPower = _notes[index].IsStarPower;
            }
            if (_splash[index]) return starPower ? _splashStarPowerColor : _splashColor;
            return starPower ? _starPowerColor : _color;
        }

        public void SetColors(Color normal, Color starPower)
        {
            _color = SustainLine.GetBrighterColorIfTooDark(normal);
            _starPowerColor = SustainLine.GetBrighterColorIfTooDark(starPower);
        }

        public void SetBeatPhase(float phase)
        {
            if (_material != null && float.IsFinite(phase))
                _material.SetFloat("_BeatPhase", phase - Mathf.Floor(phase));
        }

        public void Render(double visualTime, float speed, float farZ)
        {
            if ((_sustains.Count == 0 && _stompCues.Count == 0) || _mesh == null ||
                speed <= 0 || !double.IsFinite(visualTime)) return;
            _lastSpeed = speed; _lastFarZ = farZ;
            if (visualTime < _lastTime)
            {
                _first = 0;
                _firstStompCue = 0;
            }
            _lastTime = visualTime;
            if (_active != null && (visualTime >= _active.HiHatSustain.EndTime || !_active.WasHit))
                _active = null;
            SetBeatPhase((float)(QuarterNoteAt(visualTime, 0) % 1));
            ClearGeometry();
            var sustains = _sustains;
            while (_first < sustains.Count && sustains[_first].EndTime <= visualTime) _first++;
            double visibleEnd = visualTime + (farZ - TrackPlayer.STRIKE_LINE_POS) / speed;
            for (int i = _first; i < sustains.Count; i++)
            {
                var sustain = sustains[i];
                if (sustain.StartTime >= visibleEnd) break;
                // An early renewal already owns the ringing strip at the fret.
                // Do not draw the remaining front of the interval it replaced.
                if (_active != null && sustain.EndTick <= _active.Tick && _active.Time > visualTime) continue;
                bool held = ReferenceEquals(_active, _notes[i]);
                bool missed = _notes[i].WasMissed;
                bool carried = _connectSequential && _carriedExpansion.Contains(i) && !missed;
                var color = missed ? Color.gray : RingColor(i);
                color.a = missed ? .12f : held || carried ? _heldOpacity : _waitingOpacity;
                AddInterval(sustain, i, held ? visualTime : Math.Max(visualTime, sustain.StartTime),
                    Math.Min(visibleEnd, sustain.EndTime), visualTime, speed, color, held || carried, missed);
            }
            AddStompCues(visualTime, visibleEnd, speed);
            if (!_loggedTail && _vertices.Count > 0)
            {
                _loggedTail = true;
                YargLogger.LogInfo($"Hi-hat sustain mesh: {_vertices.Count} vertices, width {_width}, shader {_material.shader.name}");
            }
            UploadGeometry(visualTime, farZ);
        }

        private void AddStompCues(double now, double visibleEnd, float speed)
        {
            double CueTime(HiHatStompCue cue, uint tick) =>
                cue.Note.Time + (_sync.TickToTime(tick) - _sync.TickToTime(cue.Note.Tick));

            while (_firstStompCue < _stompCues.Count &&
                   CueTime(_stompCues[_firstStompCue], _stompCues[_firstStompCue].EndTick) < now)
                _firstStompCue++;

            bool showPhrase = !((DrumsEngineParameters) _engine.BaseParameters).NoStarPowerOverlap ||
                !_engine.EngineStats.IsStarPowerActive;
            for (int i = _firstStompCue; i < _stompCues.Count; i++)
            {
                var cue = _stompCues[i];
                double start = CueTime(cue, cue.StartTick);
                if (start >= visibleEnd) break;

                var color = showPhrase && cue.Note.IsStarPower ? _starPowerColor : _color;
                if (cue.IsBar)
                {
                    // A distinct pedal bar is aligned to the same strike line as the stick gems.
                    float z = TrackPlayer.STRIKE_LINE_POS + (float) (start - now) * speed;
                    color = Color.Lerp(color, Color.white, .55f);
                    color.a = .95f;
                    AddStompStrip(z - .065f, z + .065f, _fretWidth * .86f, color, 1, 1, true);
                    continue;
                }

                double end = Math.Min(visibleEnd, CueTime(cue, cue.EndTick));
                start = Math.Max(now, start);
                if (end <= start) continue;

                double fadeStart = CueTime(cue, cue.FadeOriginTick);
                uint fadeTicks = Math.Min(cue.Note.Tick - cue.FadeOriginTick, Math.Max(1u, _sync.Resolution / 2));
                double fadeEnd = CueTime(cue, cue.FadeOriginTick + fadeTicks);
                color.a = _waitingOpacity;
                float Opacity(double time) => Mathf.Clamp01((float) ((time - fadeStart) / (fadeEnd - fadeStart)));
                void AddRibbon(double from, double to) => AddStompStrip(
                    TrackPlayer.STRIKE_LINE_POS + (float) (from - now) * speed,
                    TrackPlayer.STRIKE_LINE_POS + (float) (to - now) * speed,
                    _width, color, Opacity(from), Opacity(to), false);
                if (start < fadeEnd && fadeEnd < end)
                {
                    AddRibbon(start, fadeEnd);
                    start = fadeEnd;
                }
                AddRibbon(start, end);
            }
        }

        private void AddStompStrip(float startZ, float endZ, float width, Color color,
            float startOpacity, float endOpacity, bool isBar)
        {
            float center = isBar ? (_headUV - .5f) * _width : 0;
            int first = _vertices.Count;
            int columns = Math.Max(1, Mathf.CeilToInt(width / .06f));
            for (int column = 0; column <= columns; column++)
            {
                float u = (float) column / columns;
                float x = center + (u - .5f) * width;
                AddVertex(x, startZ, u, 0, startOpacity);
                AddVertex(x, endZ, u, 1, endOpacity);
                if (column == 0) continue;
                int left = first + 2 * (column - 1);
                _triangles.Add(left); _triangles.Add(left + 1); _triangles.Add(left + 2);
                _triangles.Add(left + 2); _triangles.Add(left + 1); _triangles.Add(left + 3);
            }

            void AddVertex(float x, float z, float u, float v, float opacity)
            {
                _vertices.Add(new Vector3(x, isBar ? .006f : 0, z));
                _uv.Add(new Vector2(u, v));
                _fade.Add(new Vector2(1, 0));
                _state.Add(new Vector2(0, 1));
                _waves.Add(new Vector4(0, 0, 0, 1));
                _envelopes.Add(new Vector3(1, isBar ? 3 : 2, 1));
                var tint = color;
                tint.a *= opacity;
                _colors.Add(tint);
            }
        }

        private void ClearGeometry()
        {
            _vertices.Clear(); _uv.Clear(); _fade.Clear(); _state.Clear(); _waves.Clear(); _envelopes.Clear(); _colors.Clear(); _triangles.Clear();
        }

        private void UploadGeometry(double visualTime, float farZ)
        {
            _mesh.Clear();
            _mesh.SetVertices(_vertices); _mesh.SetUVs(0, _uv); _mesh.SetUVs(1, _fade); _mesh.SetUVs(2, _state);
            _mesh.SetUVs(3, _waves);
            _mesh.SetUVs(4, _envelopes);
            _mesh.SetColors(_colors); _mesh.SetTriangles(_triangles, 0);
            _mesh.RecalculateBounds();
            _material.SetFloat("_VisualTime", (float)visualTime);
            _material.SetFloat("_FarZ", farZ);
        }

        private void AddInterval(EliteHiHatSustain sustain, int index, double start, double end,
            double now, float speed, Color color, bool held, bool missed)
        {
            if (end <= start) return;
            var sustains = _sustains;
            int firstIndex = _connectSequential ? _connectedStarts[index] : index;
            int lastIndex = _connectSequential ? _connectedEnds[index] : index;
            var firstSustain = sustains[firstIndex];
            var lastSustain = sustains[lastIndex];
            double duration = Math.Max(lastSustain.EndTime - firstSustain.StartTime, .000001);
            bool pedal = _pedalOrigins[index];
            double offset = _sync == null ? 0 : sustain.StartTime - _sync.TickToTime(sustain.StartTick);
            double front = held ? now : firstSustain.StartTime;
            double origin = QuarterNote(front);
            // A separate continuous clock avoids jumps when the fractional
            // quarter-note pulse wraps. One wave spacing takes one quarter.
            double slowPhase = QuarterNote(now);
            slowPhase -= Math.Floor(slowPhase);
            float expansion = pedal || _roundedRings ? 1 : 0;
            if (!pedal && !_roundedRings)
            {
                var source = _expansions[index];
                if (!source.IsValid && _carriedExpansion.Contains(index)) source = _carriedExpansion;
                if (source.IsValid)
                    expansion = source.Immediate ? 1 : Mathf.SmoothStep(0, 1,
                        (float)((QuarterNote(_engine.CurrentTime) - QuarterNote(source.OriginTime)) * 4));
                else if (held)
                    // A direct visual reconfiguration can retain the engine's active
                    // interval, but must never reconstruct cleared future inheritance.
                    expansion = Mathf.SmoothStep(0, 1,
                        (float)((QuarterNote(_engine.CurrentTime) - QuarterNote(sustain.StartTime)) * 4));
            }
            int ending = lastSustain.HasFade ? 0 : _pedalOrigins[lastIndex] ? 2 : 1;
            double fadeDuration = lastSustain.EndTime - lastSustain.FadeStartTime;
            double fadeQuarters = _sync == null ? 0 : Math.Min(.5,
                (lastSustain.EndTick - firstSustain.StartTick) / (double)_sync.Resolution);
            if (ending == 1)
            {
                // Isolated open hats get only a tiny soft edge at a clean cut.
                uint ticks = _sync == null ? 1 : Math.Max(1u, _sync.Resolution / 16);
                uint fadeTick = Math.Max(firstSustain.StartTick, lastSustain.EndTick - Math.Min(lastSustain.EndTick, ticks));
                fadeDuration = _sync == null ? Math.Min(.03, duration)
                    : _sync.TickToTime(lastSustain.EndTick) - _sync.TickToTime(fadeTick);
            }
            _rows.Clear(); _rows.Add(start);
            if (_sync != null)
            {
                foreach (var tempo in _sync.Tempos)
                {
                    double boundary = tempo.Time + offset;
                    if (boundary >= end) break;
                    if (boundary > start) _rows.Add(boundary);
                }
            }
            _rows.Add(end);
            var endColor = color;
            double blendStart = sustain.EndTime;
            if (_connectSequential && !missed && _runEnds[index] > index && _splash[index] != _splash[index + 1] &&
                !_notes[index + 1].WasMissed)
            {
                endColor = RingColor(index + 1);
                endColor.a = color.a;
                uint blendTicks = _sync == null ? 0 : Math.Min(_sync.Resolution / 4, (sustain.EndTick - sustain.StartTick) / 2);
                blendStart = _sync == null ? (sustain.StartTime + sustain.EndTime) * .5 :
                    _sync.TickToTime(sustain.EndTick - blendTicks) + offset;
                if (blendStart > start && blendStart < end)
                {
                    int position = _rows.BinarySearch(blendStart);
                    if (position < 0) _rows.Insert(~position, blendStart);
                }
            }
            _rowBeats.Clear();
            foreach (double time in _rows) _rowBeats.Add(QuarterNote(time));
            int first = _vertices.Count;
            // The highway bends vertices across X. Subdivide broad pedal tails so
            // their triangles follow that surface instead of cutting beneath it.
            int sections = Math.Max(1, Mathf.CeilToInt(_width / .06f));
            int axisSection = Mathf.RoundToInt(_headUV * sections);
            for (int i = 0; i <= sections; i++)
            {
                float u = (float)i / sections;
                if (axisSection > 0 && axisSection < sections)
                    u = i <= axisSection ? _headUV * i / axisSection :
                        Mathf.Lerp(_headUV, 1, (float)(i - axisSection) / (sections - axisSection));
                for (int row = 0; row < _rows.Count; row++)
                    Add(u - .5f, _rows[row], _rowBeats[row]);
                if (i == 0) continue;
                for (int row = 0; row < _rows.Count - 1; row++)
                {
                    int previous = first + (i - 1) * _rows.Count + row;
                    int next = previous + _rows.Count;
                    _triangles.Add(previous); _triangles.Add(previous + 1); _triangles.Add(next);
                    _triangles.Add(next); _triangles.Add(previous + 1); _triangles.Add(next + 1);
                }
            }
            return;

            double QuarterNote(double time) => QuarterNoteAt(time, offset);

            void Add(float side, double time, double beat)
            {
                float along = (float)((time - firstSustain.StartTime) / duration);
                float z = TrackPlayer.STRIKE_LINE_POS + (float)(time - now) * speed;
                // The ringing tail opens from its own gem to the arrival-time
                // pedal footprint. A splash starts at the full footprint.
                _vertices.Add(new Vector3(side * _width, 0, z));
                _uv.Add(new Vector2(side + .5f, (float)time));
                // Leave this unclamped: per-pixel clamping keeps the body opaque
                // until the actual fade boundary, even with only two mesh rows.
                float fade = ending == 2 || fadeDuration <= 0 ? 1 : (float)((lastSustain.EndTime - time) / fadeDuration);
                if (ending == 0 && fadeQuarters > 0)
                    fade = (float)((lastSustain.EndTick / (double)_sync.Resolution - beat) / fadeQuarters);
                _fade.Add(new Vector2(fade, held ? 1 : 0));
                _state.Add(new Vector2(missed ? 1 : 0, pedal ? 1 : 0));
                _waves.Add(new Vector4((float)(beat - origin), (float)slowPhase,
                    (float)(lastSustain.EndTime - time) * speed, (float)(time - front) * speed));
                // Full authored endpoints keep the waiting flare stable when the
                // visible geometry is clipped or its held front follows the fret.
                _envelopes.Add(new Vector3(expansion, ending, along));
                _colors.Add(time <= blendStart ? color :
                    Color.Lerp(color, endColor, (float)((time - blendStart) / (sustain.EndTime - blendStart))));
            }
        }

        private double QuarterNoteAt(double time, double offset)
        {
            if (_sync == null) return 0;
            // The public time-to-tick helpers round to integer MIDI ticks.
            // Interpolate within the tempo segment for smooth visual motion.
            double chartTime = time - offset;
            var tempo = _sync.Tempos.LowerBoundElement(chartTime) ?? _sync.Tempos[0];
            return tempo.Tick / (double)_sync.Resolution + (chartTime - tempo.Time) / tempo.SecondsPerBeat;
        }

        public void Clear(bool resetActivationTimes = true)
        {
            _active = null;
            _mesh?.Clear();
            if (resetActivationTimes)
            {
                Array.Clear(_expansions, 0, _expansions.Length);
                _carriedExpansion = default;
            }
            _first = 0;
            _firstStompCue = 0;
            _lastTime = double.NegativeInfinity;
        }

        private void OnDestroy()
        {
            if (_material != null) Destroy(_material);
            if (_mesh != null) Destroy(_mesh);
        }
    }
}

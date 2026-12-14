/*
 * Sunviz  v1.4
 * Sunviz: FL Studio project -> video placement for VEGAS Pro 16 and newer.
 *
 * Reads FL Studio projects (.flp via flp2json.exe / PyFLP) and Standard MIDI files (.mid / .midi).
 * FLP keeps what MIDI loses:
 *   - step-sequencer hits get a real length instead of "held until the song ends"
 *   - slide notes don't start a new clip (optionally they get a zoom pop)
 *   - audio clips chopped in the playlist are cut from the same spot of the source clip
 *   - tempo automation, muted tracks/clips and multiple arrangements
 *
 * SETUP
 *   Keep this file and flp2json.exe together in VEGAS's "Script Menu" folder (a subfolder is fine).
 *   VEGAS Pro 13 or older: change "using ScriptPortal.Vegas;" below to "using Sony.Vegas;".
 *
 * USE
 *   1. Click the clip to place on the timeline (or select a file in Project Media).
 *      For chopped audio clips, select the same event you rendered the sample from.
 *   2. Tools > Scripting > Sunviz, then pick the .flp.
 *   3. Tick channels, set timing and effects, press Generate. One Ctrl+Z undoes the whole run.
 *
 * Settings and effect presets are kept in %APPDATA%\Sunviz\.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using ScriptPortal.Vegas;

namespace FlpToVideo
{
    // =========================================================================================
    //  Entry point
    // =========================================================================================

    public class EntryPoint
    {
        public void FromVegas(Vegas vegas)
        {
            try
            {
                Theme.Init();
                Run(vegas);
            }
            catch (UserError ex) { Ui.Warn(null, ex.Message); }
            catch (Exception ex) { Ui.Crash(ex); }
        }

        static void Run(Vegas vegas)
        {
            Settings st = Settings.Load();
            Theme.Set(st.ThemeName);

            SourceClip source = SourceClip.Find(vegas);   // the clip selected on the timeline, if any
            Subclips subclips = Subclips.Scan(vegas);
            if (source == null && subclips.Count == 0)
                throw new UserError("Select the clip to place first.\n\nClick a video clip on the timeline, or name " +
                    "Project Media subclips after your FL channels or samples, then run Sunviz again.");

            // Reopen the last project (re-read, so FL edits since last time come along); ask only when there's none.
            IWin32Window owner = Native.VegasWindow();
            string path = st.LastFlp;
            FlpProject flp = null;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try { flp = FlpProject.Load(path); }
                catch (UserError ex) { Ui.Warn(owner, ex.Message); }
            }
            if (flp == null)
            {
                path = Ui.PickFlp(owner, st.LastFlp);
                if (path == null) return;
                flp = FlpProject.Load(path);
            }

            bool sameFile = string.Equals(st.LastFlp, path, StringComparison.OrdinalIgnoreCase);
            st.LastFlp = path;

            // the pose editors draw on the project frame, with a real frame of the clip when VEGAS can render one
            try { FrameRef.Width = vegas.Project.Video.Width; FrameRef.Height = vegas.Project.Video.Height; } catch { }
            FrameRef.Loader = delegate { return Snapshot(vegas, source); };

            Job job = null;
            using (MainForm form = new MainForm(vegas, source, subclips, flp, st, sameFile))
            {
                if (form.ShowDialog(owner) == DialogResult.OK) job = form.BuildJob();
                form.SaveTo(st);
            }
            st.Save();
            if (job != null) Generator.Run(vegas, job);
        }

        /// <summary>A frame from the middle of the selected clip, as VEGAS renders it (null if it can't).</summary>
        static Image Snapshot(Vegas vegas, SourceClip src)
        {
            if (src == null || src.Event == null) return null;
            string path = Path.Combine(Path.GetTempPath(), "sunviz_frame_" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                Timecode at = src.Event.Start + Timecode.FromMilliseconds(Math.Min(src.LengthMs / 2, 250));
                if (vegas.SaveSnapshot(path, ImageFileFormat.PNG, at) != RenderStatus.Complete || !File.Exists(path)) return null;
                using (MemoryStream ms = new MemoryStream(File.ReadAllBytes(path)))
                using (Image img = Image.FromStream(ms))
                    return new Bitmap(img);   // detached from the stream and the temp file
            }
            catch { return null; }
            finally { try { if (File.Exists(path)) File.Delete(path); } catch { } }
        }
    }

    internal sealed class UserError : Exception
    {
        public UserError(string message) : base(message) { }
    }

    internal static class Ui
    {
        public const string App = "Sunviz";
        /// <summary>0 English, 1 Russian, 2 Spanish.</summary>
        public static int LangIndex;

        public static string PickFlp(IWin32Window owner, string last)
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "Open FL Studio project, MIDI, or ZIP";
                d.Filter = "Supported projects (*.flp;*.mid;*.midi;*.zip)|*.flp;*.mid;*.midi;*.zip|FL Studio projects (*.flp)|*.flp|MIDI files (*.mid;*.midi)|*.mid;*.midi|ZIP archives (*.zip)|*.zip|All files (*.*)|*.*";
                try
                {
                    if (!string.IsNullOrEmpty(last))
                    {
                        string dir = Path.GetDirectoryName(last);
                        if (Directory.Exists(dir)) d.InitialDirectory = dir;
                        if (File.Exists(last)) d.FileName = Path.GetFileName(last);
                    }
                }
                catch { }
                return d.ShowDialog(owner) == DialogResult.OK ? d.FileName : null;
            }
        }

        public static string ChooseProject(IWin32Window owner, string[] projects)
        {
            if (projects == null || projects.Length == 0) return null;
            if (projects.Length == 1) return projects[0];
            using (Form f = new Form())
            using (ListBox list = new ListBox())
            using (Button ok = new Button())
            using (Button cancel = new Button())
            {
                f.Text = "Sunviz — Select project";
                f.StartPosition = FormStartPosition.CenterParent;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MinimizeBox = false; f.MaximizeBox = false;
                f.ShowInTaskbar = false; f.ClientSize = new Size(520, 300);
                list.Dock = DockStyle.Top; list.Height = 245;
                foreach (string p in projects) list.Items.Add(p);
                list.SelectedIndex = 0;
                ok.Text = "Open"; ok.DialogResult = DialogResult.OK;
                cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel;
                ok.SetBounds(330, 260, 80, 28); cancel.SetBounds(420, 260, 90, 28);
                f.Controls.Add(list); f.Controls.Add(ok); f.Controls.Add(cancel);
                f.AcceptButton = ok; f.CancelButton = cancel;
                return f.ShowDialog(owner) == DialogResult.OK && list.SelectedIndex >= 0
                    ? projects[list.SelectedIndex] : null;
            }
        }

        public static void Warn(IWin32Window owner, string text)
        {
            MessageBox.Show(owner, text, App, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        public static bool Confirm(IWin32Window owner, string text)
        {
            return MessageBox.Show(owner, text, App, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }

        public static void Crash(Exception ex)
        {
            string[] lines = (ex.StackTrace ?? "").Split('\n');
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < lines.Length && i < 5; i++) sb.AppendLine(lines[i].Trim());
            MessageBox.Show("Something went wrong:\n\n" + ex.Message + "\n\n" + ex.GetType().Name + "\n" + sb,
                App, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // =========================================================================================
    //  What to generate
    // =========================================================================================

    internal sealed class Job
    {
        public Song Song;
        public readonly List<Part> Parts = new List<Part>();
        public double StartMs;            // timeline position of song time zero
        public bool NewTracks = true;     // false = everything goes on Target
        public VideoTrack Target;
        public int MinLen, MaxLen;        // indexes into Planner.LengthNames (0 = off)
        public int StepLen;               // index into Planner.StepNames
        public int SlideMode;             // 0 continue, 1 pop, 2 toggle, 3 new clip
        public Pose SlidePose = new Pose(112, 0, 0, 0); // where a slide sends the picture
        public double SlideEaseMs = 150;  // pop: settles back over this; toggle: glides over this
        public bool IncludeMuted;         // muted playlist tracks / clips
        public bool Audio;                // also copy the clip's audio
        public int PitchMode;             // 0 off, 1 shift the audio, 2 resample (speed follows pitch)
        public int Root = 60;             // FL key that plays the clip as-is (60 = C5)
        public int LongMode;              // 0 extend, 1 freeze, 2 stretch
        public bool Velocity = true;      // velocity -> opacity
        public bool ChordMultitrack;       // simultaneous notes -> separate video tracks
        public double Scale = 1;          // tempo override (time multiplier)
        public readonly List<EffectSpec> Effects = new List<EffectSpec>();
        public SourceClip Default;        // the clip selected on the timeline (may be null)
        public readonly Dictionary<Part, SourceClip> Sources = new Dictionary<Part, SourceClip>(); // subclip matches
        public TrackMotionSpec TrackMotion = new TrackMotionSpec();

        public EffectSpec Get(Fx type)
        {
            foreach (EffectSpec e in Effects) if (e.Type == type) return e;
            return null;
        }

        public SourceClip SourceFor(Part part)
        {
            SourceClip s;
            return Sources.TryGetValue(part, out s) ? s : Default;
        }
    }

    /// <summary>2D Track Motion pose applied to each generated video track (VEGAS TrackMotion API).</summary>
    internal sealed class TrackMotionSpec
    {
        public bool Enabled;
        public double X, Y;           // position (media center relative to frame center is handled by Width/Height)
        public double Width = 1920, Height = 1080;
        public double Angle;          // orientation Z degrees
        public double RotZ;           // rotation Z degrees
        public double RotOffX, RotOffY;
        public bool Shadow;
        public double ShadowX = 8, ShadowY = -8, ShadowBlur = 12, ShadowAlpha = 50;
        public double ShadowWidth = 1920, ShadowHeight = 1080;
        public bool RotationEnabled = true;
        public int GridCols = 1, GridRows = 1; // layout grid N×M (1×1 = full frame)
        public string Preset = "Full frame";

        public TrackMotionSpec Clone()
        {
            return (TrackMotionSpec)MemberwiseClone();
        }

        public string Serialize()
        {
            return string.Join(";", new string[] {
                Enabled ? "1" : "0",
                X.ToString(CultureInfo.InvariantCulture),
                Y.ToString(CultureInfo.InvariantCulture),
                Width.ToString(CultureInfo.InvariantCulture),
                Height.ToString(CultureInfo.InvariantCulture),
                Angle.ToString(CultureInfo.InvariantCulture),
                RotZ.ToString(CultureInfo.InvariantCulture),
                RotOffX.ToString(CultureInfo.InvariantCulture),
                RotOffY.ToString(CultureInfo.InvariantCulture),
                Shadow ? "1" : "0",
                ShadowX.ToString(CultureInfo.InvariantCulture),
                ShadowY.ToString(CultureInfo.InvariantCulture),
                ShadowBlur.ToString(CultureInfo.InvariantCulture),
                ShadowAlpha.ToString(CultureInfo.InvariantCulture),
                Preset ?? "",
                GridCols.ToString(CultureInfo.InvariantCulture),
                GridRows.ToString(CultureInfo.InvariantCulture),
                ShadowWidth.ToString(CultureInfo.InvariantCulture),
                ShadowHeight.ToString(CultureInfo.InvariantCulture),
                RotationEnabled ? "1" : "0"
            });
        }

        public static TrackMotionSpec Parse(string s)
        {
            TrackMotionSpec t = new TrackMotionSpec();
            if (string.IsNullOrEmpty(s)) return t;
            string[] p = s.Split(';');
            try
            {
                if (p.Length > 0) t.Enabled = p[0] == "1";
                if (p.Length > 1) t.X = double.Parse(p[1], CultureInfo.InvariantCulture);
                if (p.Length > 2) t.Y = double.Parse(p[2], CultureInfo.InvariantCulture);
                if (p.Length > 3) t.Width = double.Parse(p[3], CultureInfo.InvariantCulture);
                if (p.Length > 4) t.Height = double.Parse(p[4], CultureInfo.InvariantCulture);
                if (p.Length > 5) t.Angle = double.Parse(p[5], CultureInfo.InvariantCulture);
                if (p.Length > 6) t.RotZ = double.Parse(p[6], CultureInfo.InvariantCulture);
                if (p.Length > 7) t.RotOffX = double.Parse(p[7], CultureInfo.InvariantCulture);
                if (p.Length > 8) t.RotOffY = double.Parse(p[8], CultureInfo.InvariantCulture);
                if (p.Length > 9) t.Shadow = p[9] == "1";
                if (p.Length > 10) t.ShadowX = double.Parse(p[10], CultureInfo.InvariantCulture);
                if (p.Length > 11) t.ShadowY = double.Parse(p[11], CultureInfo.InvariantCulture);
                if (p.Length > 12) t.ShadowBlur = double.Parse(p[12], CultureInfo.InvariantCulture);
                if (p.Length > 13) t.ShadowAlpha = double.Parse(p[13], CultureInfo.InvariantCulture);
                if (p.Length > 14) t.Preset = p[14];
                if (p.Length > 15) int.TryParse(p[15], out t.GridCols);
                if (p.Length > 16) int.TryParse(p[16], out t.GridRows);
                if (p.Length > 17) t.ShadowWidth = double.Parse(p[17], CultureInfo.InvariantCulture);
                if (p.Length > 18) t.ShadowHeight = double.Parse(p[18], CultureInfo.InvariantCulture);
                if (p.Length > 19) t.RotationEnabled = p[19] == "1";
                if (t.GridCols < 1) t.GridCols = 1;
                if (t.GridRows < 1) t.GridRows = 1;
            }
            catch { }
            return t;
        }

        public void ApplyTo(VideoTrack track, int frameW, int frameH)
        {
            Shadow = false; // 2D Shadow is intentionally disabled in Sunviz Track Motion.
            if (track == null || !Enabled) return;
            try
            {
                TrackMotion tm = track.TrackMotion;
                if (tm == null) return;
                TrackMotionKeyframe kf = null;
                if (tm.MotionKeyframes != null && tm.MotionKeyframes.Count > 0)
                    kf = tm.MotionKeyframes[0];
                else
                    kf = tm.InsertMotionKeyframe(Timecode.FromMilliseconds(0));
                if (kf == null) return;

                double w = Width > 1 ? Width : frameW;
                double h = Height > 1 ? Height : frameH;
                kf.Width = w;
                kf.Height = h;
                kf.PositionX = X;
                kf.PositionY = Y;
                try { kf.OrientationZ = RotationEnabled ? Angle : 0; } catch { }
                try { kf.RotationZ = RotationEnabled ? RotZ : 0; } catch { }
                try { kf.RotationOffsetX = RotationEnabled ? RotOffX : 0; } catch { }
                try { kf.RotationOffsetY = RotationEnabled ? RotOffY : 0; } catch { }

            }
            catch { /* Track Motion not available on this track / host */ }
        }

        /// <summary>Add Drop Shadow OFX/DirectX on the Video Track chain (once per track).</summary>
        void TryApplyDropShadowFx(VideoTrack track)
        {
            if (track == null) return;
            try
            {
                // Already present?
                foreach (Effect e in track.Effects)
                {
                    try
                    {
                        string n = e.PlugIn != null ? e.PlugIn.Name : "";
                        if (n != null && n.IndexOf("Drop Shadow", StringComparison.OrdinalIgnoreCase) >= 0)
                            return;
                        if (n != null && n.IndexOf("Soft Shadow", StringComparison.OrdinalIgnoreCase) >= 0)
                            return;
                    }
                    catch { }
                }

                PlugInNode plugin = FindDropShadowPlugin();
                if (plugin == null) return;
                Effect fx = track.Effects.AddEffect(plugin);
                if (fx == null) return;

                // Best-effort parameter mapping (names vary by plugin build)
                try
                {
                    if (fx.IsOFX && fx.OFXEffect != null)
                    {
                        // common OFX-ish names
                        SetOfxDouble(fx, new string[] { "Blur", "BlurAmount", "blur", "Softness", "softness" }, ShadowBlur);
                        SetOfxDouble(fx, new string[] { "Intensity", "Opacity", "Strength", "Amount", "alpha" }, ShadowAlpha / 100.0);
                        SetOfxDouble(fx, new string[] { "X Offset", "OffsetX", "Distance X", "X", "x" }, ShadowX);
                        SetOfxDouble(fx, new string[] { "Y Offset", "OffsetY", "Distance Y", "Y", "y" }, ShadowY);
                        SetOfxDouble(fx, new string[] { "Distance", "distance" }, Math.Sqrt(ShadowX * ShadowX + ShadowY * ShadowY));
                        SetOfxDouble(fx, new string[] { "Angle", "angle", "Direction" }, Math.Atan2(ShadowY, ShadowX) * 180.0 / Math.PI);
                    }
                }
                catch { }
            }
            catch { }
        }

        static PlugInNode FindDropShadowPlugin()
        {
            try
            {
                // Prefer names commonly shipped with VEGAS
                string[] names = {
                    "Drop Shadow", "Soft Drop Shadow", "Soft Shadow",
                    "VEGAS Drop Shadow", "MAGIX Drop Shadow", "Sony Drop Shadow",
                    "S_DropShadow", "S_Drop Shadow", "DropShadow",
                    "Shadow", "3D Drop Shadow", "Cast Shadow"
                };
                foreach (string name in names)
                {
                    try
                    {
                        PlugInNode n = VegasApp.VideoFX.GetChildByName(name);
                        if (n != null) return n;
                    }
                    catch { }
                }
                // Deep search
                return FindPluginRecursive(VegasApp.VideoFX, "shadow");
            }
            catch { return null; }
        }

        static PlugInNode FindPluginRecursive(PlugInNode root, string needle)
        {
            if (root == null) return null;
            try
            {
                if (root.Name != null && root.Name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
                    && root.Name.IndexOf("Drop", StringComparison.OrdinalIgnoreCase) >= 0)
                    return root;
            }
            catch { }
            try
            {
                foreach (PlugInNode child in root)
                {
                    PlugInNode f = FindPluginRecursive(child, needle);
                    if (f != null) return f;
                }
            }
            catch { }
            return null;
        }

        static void SetOfxDouble(Effect fx, string[] names, double value)
        {
            foreach (string name in names)
            {
                try
                {
                    OFXParameter p = fx.OFXEffect.FindParameterByName(name);
                    if (p == null) continue;
                    OFXDoubleParameter d = p as OFXDoubleParameter;
                    if (d != null) { d.Value = value; return; }
                }
                catch { }
            }
        }

        // Cached host for plugin lookup during ApplyTo
        internal static Vegas VegasApp;

        static void TrySet(object o, string prop, double v)
        {
            try
            {
                System.Reflection.PropertyInfo pi = o.GetType().GetProperty(prop);
                if (pi == null || !pi.CanWrite) return;
                if (pi.PropertyType == typeof(float)) pi.SetValue(o, (float)v, null);
                else if (pi.PropertyType == typeof(double)) pi.SetValue(o, v, null);
                else if (pi.PropertyType == typeof(int)) pi.SetValue(o, (int)Math.Round(v), null);
                else pi.SetValue(o, Convert.ChangeType(v, pi.PropertyType), null);
            }
            catch { }
        }

        static void TrySetBool(object o, string prop, bool v)
        {
            try
            {
                System.Reflection.PropertyInfo pi = o.GetType().GetProperty(prop);
                if (pi != null && pi.CanWrite && pi.PropertyType == typeof(bool))
                    pi.SetValue(o, v, null);
            }
            catch { }
        }
    }

    internal sealed class SourceClip
    {
        public VideoEvent Event;          // timeline clip (copied per note), or
        public Media Media;               // Project Media subclip (new event per note)
        public Track Track;
        public AudioEvent AudioEvent;     // audio grouped with Event (same start), if any
        public string Name = "", From = "";
        public double LengthMs, Rate = 1;
        public float Gain = 1;
        public int SelectedCount = 1;

        public double MediaSpanMs { get { return LengthMs * Rate; } }

        public bool HasAudio
        {
            get
            {
                if (AudioEvent != null) return true;
                try { return Media != null && Media.HasAudio(); } catch { return false; }
            }
        }

        public static SourceClip FromMedia(Media m, string name)
        {
            SourceClip s = new SourceClip();
            s.Media = m;
            s.Name = name;
            s.From = "subclip";
            s.LengthMs = m.Length.ToMilliseconds();
            Subclip sc = m as Subclip;
            try
            {
                // some VEGAS versions report the parent's length for a subclip
                if (sc != null && sc.ParentMedia != null && Math.Abs(s.LengthMs - sc.ParentMedia.Length.ToMilliseconds()) < 1)
                    s.LengthMs = Math.Max(1, s.LengthMs - sc.Start.ToMilliseconds());
            }
            catch { }
            return s;
        }

        /// <summary>Only the clip selected on the timeline; Project Media selection is ignored.</summary>
        public static SourceClip Find(Vegas vegas)
        {
            SourceClip found = null;
            int count = 0;
            foreach (Track t in vegas.Project.Tracks)
            {
                if (!t.IsVideo()) continue;
                foreach (TrackEvent e in t.Events)
                {
                    VideoEvent ve = e as VideoEvent;
                    if (!e.Selected || ve == null || ve.ActiveTake == null) continue;
                    count++;
                    if (found != null) continue;
                    found = new SourceClip();
                    found.Event = ve;
                    found.Track = t;
                    found.Name = ve.ActiveTake.Name;
                    if (string.IsNullOrEmpty(found.Name) && ve.ActiveTake.Media != null)
                        found.Name = FileName(ve.ActiveTake.Media.FilePath);
                    found.From = "timeline";
                    found.LengthMs = ve.Length.ToMilliseconds();
                    found.Rate = ve.PlaybackRate > 0 ? ve.PlaybackRate : 1;
                    found.Gain = ve.FadeIn.Gain;
                    found.AudioEvent = GroupedAudio(ve);
                }
            }
            if (found != null) found.SelectedCount = count;
            return found;
        }

        public VideoEvent Create(VideoTrack track, Timecode start, Timecode length)
        {
            VideoEvent ev;
            if (Event != null)
            {
                ev = (VideoEvent)Event.Copy(track, start);
                ev.Length = length;
            }
            else
            {
                ev = track.AddVideoEvent(start, length);
                ev.AddTake(Media.GetVideoStreamByIndex(0));
            }
            return ev;
        }

        /// <summary>The matching audio for a new video copy (same start, length and take offset).</summary>
        public AudioEvent CreateAudio(AudioTrack track, VideoEvent video)
        {
            AudioEvent ev;
            if (AudioEvent != null)
            {
                ev = (AudioEvent)AudioEvent.Copy(track, video.Start);
                ev.Length = video.Length;
            }
            else
            {
                ev = track.AddAudioEvent(video.Start, video.Length);
                ev.AddTake(Media.GetAudioStreamByIndex(0));
            }
            // speed first: VEGAS rescales the take offset when the rate changes
            if (Math.Abs(video.PlaybackRate - ev.PlaybackRate) > 1e-6) Generator.SetRate(ev, video.PlaybackRate, video.Length);
            if (ev.ActiveTake != null && video.ActiveTake != null)
            {
                if (AudioEvent != null && AudioEvent.ActiveTake != null && Event != null && Event.ActiveTake != null)
                    ev.ActiveTake.Offset = AudioEvent.ActiveTake.Offset + (video.ActiveTake.Offset - Event.ActiveTake.Offset);
                else if (AudioEvent == null)
                    ev.ActiveTake.Offset = video.ActiveTake.Offset;
            }
            ev.Selected = false;
            ev.FadeIn.Length = Timecode.FromMilliseconds(0);
            ev.FadeOut.Length = Timecode.FromMilliseconds(0);
            return ev;
        }

        static AudioEvent GroupedAudio(VideoEvent ve)
        {
            try
            {
                if (!ve.IsGrouped || ve.Group == null) return null;
                foreach (TrackEvent e in ve.Group)
                {
                    AudioEvent ae = e as AudioEvent;
                    if (ae != null && ae.ActiveTake != null && Math.Abs(ae.Start.ToMilliseconds() - ve.Start.ToMilliseconds()) < 1) return ae;
                }
            }
            catch { }
            return null;
        }

        static string FileName(string path)
        {
            try { return Path.GetFileName(path); } catch { return path ?? ""; }
        }
    }

    /// <summary>
    /// Project Media subclips, findable by name. A subclip named like an FL channel or its sample file
    /// ("i am bout to try") becomes that channel's clip, so many channels can be placed in one run.
    /// </summary>
    internal sealed class Subclips
    {
        readonly Dictionary<string, SourceClip> byName = new Dictionary<string, SourceClip>();
        static readonly string[] MediaExt = { ".wav", ".mp3", ".flac", ".ogg", ".aif", ".aiff", ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4a", ".wmv" };

        public int Count { get { return byName.Count; } }

        public static Subclips Scan(Vegas vegas)
        {
            Subclips s = new Subclips();
            try
            {
                IDictionaryEnumerator en = vegas.Project.MediaPool.GetEnumerator();
                while (en.MoveNext())
                {
                    Subclip m = en.Value as Subclip;
                    if (m == null) continue;
                    try { if (!m.HasVideo()) continue; } catch { continue; }
                    List<string> names = new List<string>();
                    try { names.Add(m.Title); } catch { }
                    names.Add(en.Key as string);
                    try { names.Add(m.FilePath); } catch { }
                    string shown = null;
                    foreach (string n in names)
                    {
                        string k = Key(n);
                        if (k.Length == 0) continue;
                        if (shown == null) { shown = n.Trim(); try { shown = Path.GetFileName(shown); } catch { } }
                        if (!s.byName.ContainsKey(k)) s.byName[k] = SourceClip.FromMedia(m, shown);
                    }
                }
            }
            catch { }
            return s;
        }

        /// <summary>The subclip named after this channel or its sample, or null.</summary>
        public SourceClip Match(Part part)
        {
            SourceClip c;
            if (byName.TryGetValue(Key(part.Name), out c)) return c;
            if (byName.TryGetValue(Key(part.SampleName), out c)) return c;
            return null;
        }

        static string Key(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            string n = name.Trim();
            try { n = Path.GetFileName(n); } catch { }
            foreach (string ext in MediaExt)
                if (n.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) { n = n.Substring(0, n.Length - ext.Length); break; }
            StringBuilder b = new StringBuilder();
            bool space = false;
            foreach (char ch in n.ToLowerInvariant())
            {
                if (char.IsWhiteSpace(ch) || ch == '_') { space = b.Length > 0; continue; }
                if (space) { b.Append(' '); space = false; }
                b.Append(ch);
            }
            return b.ToString();
        }
    }

    // =========================================================================================
    //  FL Studio project reading (flp2json.exe does the parsing; this reads its JSON)
    // =========================================================================================

    internal sealed class Note
    {
        public const int Step = 1, Slide = 2, Muted = 4;
        public long Start, End;
        public int Key, Vel, Flags;
        public double SrcMs = -1, SrcEndMs = -1;   // audio clips: span of the sample (ms), -1 = untrimmed

        public bool Is(int flag) { return (Flags & flag) != 0; }
    }

    /// <summary>One FL channel: its piano-roll / step notes, or its audio clips in the playlist.</summary>
    internal sealed class Part
    {
        public int Channel;
        public bool Clips;
        public string Name = "", SampleName = "";
        public double SampleMs = -1;
        public int MaxVel = 1;
        public int Hits;                  // distinct starts (chords count once), muted excluded
        public int MutedHits;
        public bool HasSteps, HasSlides;
        public readonly List<Note> Notes = new List<Note>();

        public string Id { get { return Channel + ":" + (Clips ? "clips" : "notes"); } }
        public string ChannelText { get { return Clips ? "Clips" : "Ch " + (Channel + 1); } }
        public string Label { get { return ChannelText + " · " + Name; } }

        public string Extra
        {
            get
            {
                List<string> l = new List<string>();
                if (HasSteps) l.Add("steps");
                if (HasSlides) l.Add("slides");
                if (MutedHits > 0) l.Add(MutedHits + " muted");
                return string.Join(" · ", l.ToArray());
            }
        }

        public int CountHits(bool includeMuted)
        {
            int n = 0;
            long last = -1;
            foreach (Note x in Notes)
            {
                if (x.Is(Note.Muted) && !includeMuted) continue;
                if (!Clips && x.Is(Note.Slide)) continue;
                if (x.Start != last) { n++; last = x.Start; }
            }
            return n;
        }
    }

    internal sealed class TempoMap
    {
        readonly long[] ticks;
        readonly double[] usPerQuarter, msAt;
        readonly int ppq;

        /// <summary>changes: [tick, BPM] sorted by tick, first one at tick 0.</summary>
        public TempoMap(List<double[]> changes, int ppq)
        {
            this.ppq = Math.Max(1, ppq);
            List<long> tk = new List<long>();
            List<double> us = new List<double>();
            tk.Add(0);
            us.Add(500000);
            foreach (double[] c in changes)
            {
                if (c[1] <= 0) continue;
                long t = Math.Max(0, (long)c[0]);
                double u = 60000000.0 / c[1];
                if (t == tk[tk.Count - 1]) us[us.Count - 1] = u;
                else if (t > tk[tk.Count - 1]) { tk.Add(t); us.Add(u); }
            }
            ticks = tk.ToArray();
            usPerQuarter = us.ToArray();
            msAt = new double[ticks.Length];
            for (int i = 1; i < ticks.Length; i++)
                msAt[i] = msAt[i - 1] + (ticks[i] - ticks[i - 1]) * usPerQuarter[i - 1] / 1000.0 / this.ppq;
        }

        public double FirstBpm { get { return 60000000.0 / usPerQuarter[0]; } }
        public bool Varies { get { return ticks.Length > 1; } }

        public double TickToMs(long tick)
        {
            int i = Find(tick);
            return msAt[i] + (tick - ticks[i]) * usPerQuarter[i] / 1000.0 / ppq;
        }

        public long MsToTick(double ms)
        {
            int lo = 0, hi = ticks.Length - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (msAt[mid] <= ms) lo = mid; else hi = mid - 1;
            }
            return ticks[lo] + (long)Math.Round((ms - msAt[lo]) * 1000.0 * ppq / usPerQuarter[lo]);
        }

        int Find(long tick)
        {
            int lo = 0, hi = ticks.Length - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (ticks[mid] <= tick) lo = mid; else hi = mid - 1;
            }
            return lo;
        }
    }

    /// <summary>One arrangement of the project, ready to place.</summary>
    internal sealed class Song
    {
        public string Path = "", FileName = "", Arrangement = "";
        public int Ppq = 96;
        public TempoMap Tempo;
        public double Bpm = 120;
        public bool TempoVaries;
        public readonly List<string> MutedTracks = new List<string>();
        public int MutedClips;
        public readonly List<Part> Parts = new List<Part>();

        public double QuarterTicks { get { return Ppq; } }
        public bool HasMuted { get { return MutedTracks.Count > 0 || MutedClips > 0; } }
    }

    /// <summary>
    /// Standard MIDI File reader (format 0/1). Builds the same Song / Part / Note model as FLP so
    /// the rest of Sunviz (placement, effects, chord multitrack, …) works unchanged.
    /// </summary>
    internal static class MidiReader
    {
        public static FlpProject Load(string path)
        {
            byte[] data;
            try { data = File.ReadAllBytes(path); }
            catch (Exception ex) { throw new UserError("Couldn't read \"" + Path.GetFileName(path) + "\".\n\n" + ex.Message); }

            if (data.Length < 14 || data[0] != (byte)'M' || data[1] != (byte)'T' || data[2] != (byte)'h' || data[3] != (byte)'d')
                throw new UserError("\"" + Path.GetFileName(path) + "\" is not a valid Standard MIDI File.");

            int pos = 4;
            int hdrLen = ReadBe32(data, ref pos);
            if (hdrLen < 6) throw new UserError("MIDI header is truncated.");
            int format = ReadBe16(data, ref pos);
            int nTracks = ReadBe16(data, ref pos);
            int division = ReadBe16(data, ref pos);
            // Skip any extra header bytes
            pos = 8 + hdrLen; // 'MThd'(4) + length field already consumed differently — recompute:
            // After reading MThd, pos was 4; ReadBe32 moved to 8; then 6 bytes of header → pos=14 for standard.
            pos = 4 + 4 + hdrLen;

            if ((division & 0x8000) != 0)
                throw new UserError("SMPTE-timed MIDI files are not supported. Export the file with PPQ timing.");
            int ppq = Math.Max(1, division);

            List<MidiTrack> tracks = new List<MidiTrack>();
            for (int t = 0; t < nTracks && pos + 8 <= data.Length; t++)
            {
                if (data[pos] != (byte)'M' || data[pos + 1] != (byte)'T' || data[pos + 2] != (byte)'r' || data[pos + 3] != (byte)'k')
                    break;
                pos += 4;
                int chunkLen = ReadBe32(data, ref pos);
                int chunkEnd = Math.Min(data.Length, pos + chunkLen);
                MidiTrack tr = ParseTrack(data, pos, chunkEnd, t);
                pos = chunkEnd;
                tracks.Add(tr);
            }

            // Collect tempo map from all tracks (usually track 0)
            List<double[]> tempo = new List<double[]>();
            tempo.Add(new double[] { 0, 120 });
            foreach (MidiTrack tr in tracks)
            {
                foreach (TempoEv te in tr.Tempos)
                {
                    double bpm = te.UsPerQuarter > 0 ? 60000000.0 / te.UsPerQuarter : 120;
                    if (te.Tick == 0) tempo[0][1] = bpm;
                    else tempo.Add(new double[] { te.Tick, bpm });
                }
            }
            tempo.Sort(delegate (double[] a, double[] b) { return a[0].CompareTo(b[0]); });
            // de-dup same tick
            List<double[]> tempoClean = new List<double[]>();
            foreach (double[] c in tempo)
            {
                if (tempoClean.Count > 0 && tempoClean[tempoClean.Count - 1][0] == c[0])
                    tempoClean[tempoClean.Count - 1][1] = c[1];
                else
                    tempoClean.Add(c);
            }

            Song song = new Song();
            song.Path = path;
            song.FileName = Path.GetFileName(path);
            song.Arrangement = "MIDI";
            song.Ppq = ppq;
            song.Tempo = new TempoMap(tempoClean, ppq);
            song.Bpm = song.Tempo.FirstBpm;
            song.TempoVaries = song.Tempo.Varies;

            int partIndex = 0;
            if (format == 0 && tracks.Count == 1)
            {
                // Format 0: one track, split by channel
                Dictionary<int, Part> byCh = new Dictionary<int, Part>();
                foreach (MidiNote mn in tracks[0].Notes)
                {
                    Part part;
                    if (!byCh.TryGetValue(mn.Channel, out part))
                    {
                        part = new Part();
                        part.Channel = mn.Channel;
                        part.Name = "Channel " + (mn.Channel + 1);
                        byCh[mn.Channel] = part;
                    }
                    AddNote(part, mn);
                }
                List<int> chKeys = new List<int>(byCh.Keys);
                chKeys.Sort();
                foreach (int ch in chKeys)
                {
                    Part p = byCh[ch];
                    FinishPart(p);
                    if (p.Notes.Count > 0) song.Parts.Add(p);
                }
            }
            else
            {
                foreach (MidiTrack tr in tracks)
                {
                    if (tr.Notes.Count == 0) continue;
                    Part part = new Part();
                    part.Channel = partIndex++;
                    part.Name = tr.Name.Length > 0 ? tr.Name : ("Track " + (tr.Index + 1));
                    foreach (MidiNote mn in tr.Notes) AddNote(part, mn);
                    FinishPart(part);
                    song.Parts.Add(part);
                }
            }

            if (song.Parts.Count == 0)
                throw new UserError("\"" + Path.GetFileName(path) + "\" has no notes.");

            FlpProject proj = new FlpProject();
            proj.Path = path;
            proj.FileName = Path.GetFileName(path);
            proj.Version = "MIDI format " + format + " · " + ppq + " PPQ";
            proj.Arrangements.Add(song);
            proj.Current = 0;
            return proj;
        }

        static void AddNote(Part part, MidiNote mn)
        {
            Note n = new Note();
            n.Start = mn.Start;
            n.End = Math.Max(mn.Start + 1, mn.End);
            n.Key = mn.Key;
            n.Vel = Math.Max(1, Math.Min(127, mn.Vel));
            n.Flags = 0;
            part.Notes.Add(n);
        }

        static void FinishPart(Part part)
        {
            part.Notes.Sort(delegate (Note a, Note b)
            {
                int c = a.Start.CompareTo(b.Start);
                return c != 0 ? c : a.Key.CompareTo(b.Key);
            });
            part.MaxVel = 1;
            foreach (Note n in part.Notes) if (n.Vel > part.MaxVel) part.MaxVel = n.Vel;
            part.Hits = part.CountHits(false);
            part.MutedHits = 0;
        }

        sealed class MidiNote
        {
            public long Start, End;
            public int Key, Vel, Channel;
        }
        sealed class TempoEv
        {
            public long Tick;
            public int UsPerQuarter;
        }
        sealed class MidiTrack
        {
            public int Index;
            public string Name = "";
            public readonly List<MidiNote> Notes = new List<MidiNote>();
            public readonly List<TempoEv> Tempos = new List<TempoEv>();
        }
        struct OpenNote
        {
            public long Start;
            public int Vel;
        }

        static MidiTrack ParseTrack(byte[] data, int pos, int end, int index)
        {
            MidiTrack tr = new MidiTrack();
            tr.Index = index;
            long tick = 0;
            int running = -1;
            // key = channel<<8 | note
            Dictionary<int, OpenNote> open = new Dictionary<int, OpenNote>();

            while (pos < end)
            {
                long delta = ReadVlq(data, ref pos, end);
                tick += delta;
                if (pos >= end) break;
                int status = data[pos];
                if (status < 0x80)
                {
                    if (running < 0) break;
                    // running status — don't advance pos; data byte is current
                }
                else
                {
                    pos++;
                    running = status;
                }

                int st = running;
                if (st == 0xFF)
                {
                    if (pos >= end) break;
                    int type = data[pos++];
                    int len = (int)ReadVlq(data, ref pos, end);
                    int metaEnd = Math.Min(end, pos + len);
                    if (type == 0x51 && len >= 3) // Set Tempo
                    {
                        int us = (data[pos] << 16) | (data[pos + 1] << 8) | data[pos + 2];
                        TempoEv te = new TempoEv();
                        te.Tick = tick;
                        te.UsPerQuarter = us;
                        tr.Tempos.Add(te);
                    }
                    else if ((type == 0x03 || type == 0x01) && len > 0 && tr.Name.Length == 0) // Track/sequence name or text
                    {
                        try { tr.Name = Encoding.Default.GetString(data, pos, len).Trim(); } catch { }
                    }
                    else if (type == 0x2F) // End of track
                    {
                        pos = metaEnd;
                        break;
                    }
                    pos = metaEnd;
                    running = -1; // meta clears running status
                    continue;
                }
                if (st == 0xF0 || st == 0xF7) // SysEx
                {
                    int len = (int)ReadVlq(data, ref pos, end);
                    pos = Math.Min(end, pos + len);
                    running = -1;
                    continue;
                }

                int eventType = st & 0xF0;
                int channel = st & 0x0F;
                if (eventType == 0x80 || eventType == 0x90)
                {
                    if (pos + 1 >= end) break;
                    int note = data[pos++];
                    int vel = data[pos++];
                    int keyId = (channel << 8) | (note & 0x7F);
                    if (eventType == 0x90 && vel > 0)
                    {
                        OpenNote on;
                        on.Start = tick;
                        on.Vel = vel;
                        open[keyId] = on;
                    }
                    else
                    {
                        OpenNote on;
                        if (open.TryGetValue(keyId, out on))
                        {
                            MidiNote mn = new MidiNote();
                            mn.Start = on.Start;
                            mn.End = Math.Max(on.Start + 1, tick);
                            mn.Key = note & 0x7F;
                            mn.Vel = on.Vel;
                            mn.Channel = channel;
                            tr.Notes.Add(mn);
                            open.Remove(keyId);
                        }
                    }
                }
                else if (eventType == 0xA0 || eventType == 0xB0 || eventType == 0xE0)
                {
                    pos = Math.Min(end, pos + 2);
                }
                else if (eventType == 0xC0 || eventType == 0xD0)
                {
                    pos = Math.Min(end, pos + 1);
                }
                else
                {
                    // Unknown / system — stop using running status
                    running = -1;
                }
            }

            // Close hanging notes at last tick
            foreach (KeyValuePair<int, OpenNote> kv in open)
            {
                MidiNote mn = new MidiNote();
                mn.Start = kv.Value.Start;
                mn.End = Math.Max(kv.Value.Start + 1, tick);
                mn.Key = kv.Key & 0x7F;
                mn.Vel = kv.Value.Vel;
                mn.Channel = (kv.Key >> 8) & 0x0F;
                tr.Notes.Add(mn);
            }
            return tr;
        }

        static int ReadBe16(byte[] d, ref int pos)
        {
            int v = (d[pos] << 8) | d[pos + 1];
            pos += 2;
            return v;
        }
        static int ReadBe32(byte[] d, ref int pos)
        {
            int v = (d[pos] << 24) | (d[pos + 1] << 16) | (d[pos + 2] << 8) | d[pos + 3];
            pos += 4;
            return v;
        }
        static long ReadVlq(byte[] d, ref int pos, int end)
        {
            long v = 0;
            for (int i = 0; i < 4 && pos < end; i++)
            {
                byte b = d[pos++];
                v = (v << 7) | ((long)b & 0x7F);
                if ((b & 0x80) == 0) break;
            }
            return v;
        }
    }

    internal sealed class FlpProject
    {
        public string Path = "", FileName = "", Version = "";
        public readonly List<Song> Arrangements = new List<Song>();
        public int Current;

        public static FlpProject Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                throw new UserError("File not found:\n" + path);

            string ext = System.IO.Path.GetExtension(path) ?? "";
            // ---- MIDI: parsed in-process (no flp2json) ----
            if (IsMidiExtension(ext))
                return MidiReader.Load(path);

            string exe = FindTool();
            if (exe == null)
                throw new UserError("flp2json.exe wasn't found.\n\nKeep it in the same folder as this script:\n" + ScriptDir());

            string json = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sunviz_" + Guid.NewGuid().ToString("N") + ".json");
            string extractDir = null;
            string projectPath = path;
            try
            {
                if (string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase))
                {
                    extractDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Sunviz_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(extractDir);
                    ExtractZip(path, extractDir);
                    List<string> found = new List<string>();
                    found.AddRange(Directory.GetFiles(extractDir, "*.flp", SearchOption.AllDirectories));
                    found.AddRange(Directory.GetFiles(extractDir, "*.mid", SearchOption.AllDirectories));
                    found.AddRange(Directory.GetFiles(extractDir, "*.midi", SearchOption.AllDirectories));
                    string[] projects = found.ToArray();
                    Array.Sort(projects, StringComparer.OrdinalIgnoreCase);
                    if (projects.Length == 0)
                        throw new UserError("The ZIP archive does not contain an FL Studio project (.flp) or a MIDI file (.mid / .midi).");
                    projectPath = Ui.ChooseProject(null, projects);
                    if (projectPath == null) throw new UserError("No project was selected from the ZIP archive.");
                    string pext = System.IO.Path.GetExtension(projectPath) ?? "";
                    if (IsMidiExtension(pext))
                        return MidiReader.Load(projectPath);
                }
                if (!string.Equals(System.IO.Path.GetExtension(projectPath), ".flp", StringComparison.OrdinalIgnoreCase))
                    throw new UserError("Please select an FL Studio project (.flp), a MIDI file (.mid / .midi), or a ZIP archive.");

                ProcessStartInfo psi = new ProcessStartInfo(exe, Quote(projectPath) + " " + Quote(json));
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                psi.RedirectStandardOutput = true;
                string err;
                int code;
                Cursor old = Cursor.Current;
                Cursor.Current = Cursors.WaitCursor;
                try
                {
                    using (Process p = Process.Start(psi))
                    {
                        p.StandardOutput.ReadToEndAsync();
                        err = p.StandardError.ReadToEnd();
                        if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } throw new UserError("Reading the project took too long."); }
                        code = p.ExitCode;
                    }
                }
                finally { Cursor.Current = old; }
                if (code != 0 || !File.Exists(json))
                    throw new UserError("Couldn't read \"" + System.IO.Path.GetFileName(path) + "\".\n\n" + (err ?? "").Trim());
                return FromJson(path, Json.Parse(File.ReadAllText(json, Encoding.UTF8)));
            }
            finally
            {
                try { if (File.Exists(json)) File.Delete(json); } catch { }
                try { if (extractDir != null && Directory.Exists(extractDir)) Directory.Delete(extractDir, true); } catch { }
            }
        }

        // Extract ZIP without depending on System.IO.Compression.FileSystem.
        // Primary path: System.IO.Compression.ZipArchive via reflection (pure managed).
        // Fallback: Windows Shell.Application (built into Explorer, no external tools).
        static void ExtractZip(string archive, string destination)
        {
            Exception managedError = null;
            try
            {
                ExtractZipManaged(archive, destination);
                return;
            }
            catch (Exception ex)
            {
                managedError = ex;
                while (managedError.InnerException != null) managedError = managedError.InnerException;
            }

            try
            {
                ExtractZipShell(archive, destination);
                return;
            }
            catch (Exception shellEx)
            {
                Exception cause = shellEx;
                while (cause.InnerException != null) cause = cause.InnerException;
                string detail = managedError != null
                    ? "Managed: " + managedError.Message + "\nShell: " + cause.Message
                    : cause.Message;
                throw new UserError("Couldn't extract the ZIP archive.\n\n" + detail +
                    "\n\nSunviz extracts ZIPs with System.IO.Compression (no extra DLLs) and falls back to the built-in Windows Explorer ZIP support. No external ZIP utility is required.");
            }
        }

        static void ExtractZipManaged(string archive, string destination)
        {
            object zip = null;
            FileStream file = null;
            try
            {
                System.Reflection.Assembly compression = System.Reflection.Assembly.Load("System.IO.Compression");
                Type archiveType = compression.GetType("System.IO.Compression.ZipArchive", true);
                Type modeType = compression.GetType("System.IO.Compression.ZipArchiveMode", true);
                object readMode = Enum.Parse(modeType, "Read");
                file = File.OpenRead(archive);
                // ZipArchive(Stream, ZipArchiveMode, bool leaveOpen)
                zip = Activator.CreateInstance(archiveType, new object[] { file, readMode, false });

                string root = System.IO.Path.GetFullPath(destination);
                if (!root.EndsWith(System.IO.Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    root += System.IO.Path.DirectorySeparatorChar;

                System.Collections.IEnumerable entries =
                    (System.Collections.IEnumerable)archiveType.GetProperty("Entries").GetValue(zip, null);
                foreach (object entry in entries)
                {
                    Type entryType = entry.GetType();
                    string name = Convert.ToString(entryType.GetProperty("FullName").GetValue(entry, null));
                    if (string.IsNullOrEmpty(name)) continue;

                    // ZIP paths are relative. Reject rooted paths and traversal attempts.
                    string relative = name.Replace('/', System.IO.Path.DirectorySeparatorChar).Replace('\\', System.IO.Path.DirectorySeparatorChar);
                    if (System.IO.Path.IsPathRooted(relative)) throw new Exception("The archive contains an unsafe absolute path.");
                    string target = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relative));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("The archive contains an unsafe path: " + name);

                    if (name.EndsWith("/", StringComparison.Ordinal) || name.EndsWith("\\", StringComparison.Ordinal))
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }

                    string parent = System.IO.Path.GetDirectoryName(target);
                    if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);

                    // Prefer Open() then manual copy (avoids ExtractToFile / FileSystem dependency)
                    System.Reflection.MethodInfo openMethod = entryType.GetMethod("Open", Type.EmptyTypes);
                    if (openMethod == null) throw new Exception("ZipArchiveEntry.Open not found.");
                    object input = openMethod.Invoke(entry, null);
                    try
                    {
                        using (Stream source = (Stream)input)
                        using (FileStream output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            byte[] buffer = new byte[81920];
                            int read;
                            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                                output.Write(buffer, 0, read);
                        }
                    }
                    finally
                    {
                        IDisposable disposable = input as IDisposable;
                        if (disposable != null) disposable.Dispose();
                    }
                }
            }
            finally
            {
                IDisposable d = zip as IDisposable;
                if (d != null) d.Dispose();
                if (file != null) file.Dispose();
            }
        }

        // Fallback using the Shell.Application COM object that ships with Windows Explorer.
        // Uses careful late-binding and a short wait so CopyHere finishes before we return.
        static void ExtractZipShell(string archive, string destination)
        {
            Type shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) throw new Exception("Shell.Application ProgID not available.");

            object shell = Activator.CreateInstance(shellType);
            object zipNs = shellType.InvokeMember("NameSpace", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { archive });
            if (zipNs == null) throw new Exception("Could not open the ZIP as a Shell folder (NameSpace returned null).");

            object destNs = shellType.InvokeMember("NameSpace", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { destination });
            if (destNs == null) throw new Exception("Could not open the destination folder.");

            // Items collection
            object items = zipNs.GetType().InvokeMember("Items", System.Reflection.BindingFlags.InvokeMethod, null, zipNs, null);
            if (items == null) throw new Exception("ZIP Items collection is empty or unavailable.");

            // CopyHere options: 4 = no progress UI, 16 = yes to all, 512 = no confirm mkdir, 1024 = no error UI
            // Combined flags commonly used for silent extract.
            object[] copyArgs = new object[] { items, 4 | 16 | 512 | 1024 };
            destNs.GetType().InvokeMember("CopyHere", System.Reflection.BindingFlags.InvokeMethod, null, destNs, copyArgs);

            // Shell CopyHere is asynchronous. Wait until the expected number of top-level items appear
            // or a timeout expires.
            int expected = 0;
            try
            {
                object countObj = items.GetType().InvokeMember("Count", System.Reflection.BindingFlags.GetProperty, null, items, null);
                expected = Convert.ToInt32(countObj);
            }
            catch { expected = 1; }

            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                System.Threading.Thread.Sleep(150);
                try
                {
                    object destItems = destNs.GetType().InvokeMember("Items", System.Reflection.BindingFlags.InvokeMethod, null, destNs, null);
                    object destCount = destItems.GetType().InvokeMember("Count", System.Reflection.BindingFlags.GetProperty, null, destItems, null);
                    if (Convert.ToInt32(destCount) >= expected) break;
                }
                catch { /* keep waiting */ }
            }

            // Final sanity: at least one file should exist under destination
            string[] any = Directory.GetFiles(destination, "*", SearchOption.AllDirectories);
            if (any.Length == 0)
                throw new Exception("Shell extraction finished but no files were written (timeout or access denied).");
        }

        static string Quote(string s) { return "\"" + s.Replace("\"", "\\\"") + "\""; }

        static string ScriptDir()
        {
            try { return System.IO.Path.GetDirectoryName(Script.File); } catch { return ""; }
        }

        static bool IsMidiExtension(string ext)
        {
            return string.Equals(ext, ".mid", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".midi", StringComparison.OrdinalIgnoreCase);
        }

        static string FindTool()
        {
            List<string> dirs = new List<string>();
            dirs.Add(ScriptDir());
            dirs.Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Sunviz"));
            dirs.Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Vegas Script Menu\\SUNVIZ"));
            foreach (string d in dirs)
            {
                try
                {
                    string f = System.IO.Path.Combine(d ?? "", "flp2json.exe");
                    if (File.Exists(f)) return f;
                }
                catch { }
            }
            return null;
        }

        static FlpProject FromJson(string path, object root)
        {
            Dictionary<string, object> d = root as Dictionary<string, object>;
            if (d == null) throw new UserError("flp2json.exe returned something unexpected.");
            FlpProject f = new FlpProject();
            f.Path = path;
            f.FileName = System.IO.Path.GetFileName(path);
            f.Version = Json.Str(d, "version");
            int ppq = Math.Max(1, (int)Json.Num(d, "ppq", 96));

            foreach (object ao in Json.List(d, "arrangements"))
            {
                Dictionary<string, object> a = ao as Dictionary<string, object>;
                if (a == null) continue;
                Song s = new Song();
                s.Path = path;
                s.FileName = f.FileName;
                s.Arrangement = Json.Str(a, "name");
                s.Ppq = ppq;
                List<double[]> tempo = new List<double[]>();
                foreach (object t in Json.List(a, "tempo"))
                {
                    List<object> pair = t as List<object>;
                    if (pair != null && pair.Count >= 2) tempo.Add(new double[] { Json.ToNum(pair[0]), Json.ToNum(pair[1]) });
                }
                if (tempo.Count == 0) tempo.Add(new double[] { 0, Json.Num(d, "bpm", 120) });
                s.Tempo = new TempoMap(tempo, ppq);
                s.Bpm = s.Tempo.FirstBpm;
                s.TempoVaries = s.Tempo.Varies;
                foreach (object m in Json.List(a, "mutedTracks")) s.MutedTracks.Add(m as string ?? "");
                s.MutedClips = (int)Json.Num(a, "mutedClips", 0);

                foreach (object po in Json.List(a, "parts"))
                {
                    Dictionary<string, object> pd = po as Dictionary<string, object>;
                    if (pd == null) continue;
                    Part part = new Part();
                    part.Channel = (int)Json.Num(pd, "channel", 0);
                    part.Clips = Json.Str(pd, "kind") == "clips";
                    part.Name = Clean(Json.Str(pd, "name"));
                    if (part.Name.Length == 0) part.Name = "Channel " + (part.Channel + 1);
                    part.SampleMs = Json.Num(pd, "sampleMs", -1);
                    try { part.SampleName = System.IO.Path.GetFileNameWithoutExtension(Json.Str(pd, "sample")); } catch { }
                    foreach (object io in Json.List(pd, "items"))
                    {
                        List<object> it = io as List<object>;
                        if (it == null || it.Count < 5) continue;
                        Note n = new Note();
                        n.Start = (long)Json.ToNum(it[0]);
                        n.End = Math.Max(n.Start, (long)Json.ToNum(it[1]));
                        n.Flags = (int)Json.ToNum(it[4]);
                        if (part.Clips)
                        {
                            n.SrcMs = Json.ToNum(it[2]);
                            n.SrcEndMs = Json.ToNum(it[3]);
                            if (n.SrcEndMs < 0 && part.SampleMs > n.SrcMs) n.SrcEndMs = part.SampleMs; // untrimmed = whole sample
                            n.Vel = 100;
                        }
                        else
                        {
                            n.Key = (int)Json.ToNum(it[2]);
                            n.Vel = (int)Json.ToNum(it[3]);
                            if (n.Is(Note.Step)) part.HasSteps = true;
                            if (n.Is(Note.Slide)) part.HasSlides = true;
                        }
                        if (n.Vel > part.MaxVel) part.MaxVel = n.Vel;
                        part.Notes.Add(n);
                    }
                    part.Notes.Sort(delegate (Note x, Note y) { int c = x.Start.CompareTo(y.Start); return c != 0 ? c : x.End.CompareTo(y.End); });
                    part.Hits = part.CountHits(false);
                    part.MutedHits = part.CountHits(true) - part.Hits;
                    if (part.Notes.Count > 0) s.Parts.Add(part);
                }
                if (Json.Bool(a, "current")) f.Current = f.Arrangements.Count;
                f.Arrangements.Add(s);
            }
            if (f.Arrangements.Count == 0) throw new UserError("\"" + f.FileName + "\" has no playlist arrangement.");
            bool any = false;
            foreach (Song s in f.Arrangements) if (s.Parts.Count > 0) any = true;
            if (!any) throw new UserError("\"" + f.FileName + "\" has nothing in its playlist to place.");
            return f;
        }

        static string Clean(string s)
        {
            if (s == null) return "";
            StringBuilder b = new StringBuilder();
            foreach (char c in s) if (!char.IsControl(c)) b.Append(c);
            return b.ToString().Trim();
        }
    }

    /// <summary>Minimal JSON reader: objects -> Dictionary, arrays -> List, numbers -> double.</summary>
    internal static class Json
    {
        public static object Parse(string s)
        {
            int p = 0;
            object v = Value(s, ref p);
            return v;
        }

        public static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v is string ? (string)v : "";
        }

        public static double Num(Dictionary<string, object> d, string k, double fallback)
        {
            object v;
            return d.TryGetValue(k, out v) && v is double ? (double)v : fallback;
        }

        public static bool Bool(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v is bool && (bool)v;
        }

        public static List<object> List(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v is List<object> ? (List<object>)v : new List<object>();
        }

        public static double ToNum(object v) { return v is double ? (double)v : 0; }

        static void Ws(string s, ref int p) { while (p < s.Length && char.IsWhiteSpace(s[p])) p++; }

        static object Value(string s, ref int p)
        {
            Ws(s, ref p);
            if (p >= s.Length) throw new UserError("flp2json.exe returned incomplete data.");
            char c = s[p];
            if (c == '{')
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                p++;
                Ws(s, ref p);
                if (p < s.Length && s[p] == '}') { p++; return d; }
                while (p < s.Length)
                {
                    Ws(s, ref p);
                    string k = Text(s, ref p);
                    Ws(s, ref p);
                    p++; // ':'
                    d[k] = Value(s, ref p);
                    Ws(s, ref p);
                    if (p < s.Length && s[p] == ',') { p++; continue; }
                    p++; // '}'
                    break;
                }
                return d;
            }
            if (c == '[')
            {
                List<object> l = new List<object>();
                p++;
                Ws(s, ref p);
                if (p < s.Length && s[p] == ']') { p++; return l; }
                while (p < s.Length)
                {
                    l.Add(Value(s, ref p));
                    Ws(s, ref p);
                    if (p < s.Length && s[p] == ',') { p++; continue; }
                    p++; // ']'
                    break;
                }
                return l;
            }
            if (c == '"') return Text(s, ref p);
            if (string.CompareOrdinal(s, p, "true", 0, 4) == 0) { p += 4; return true; }
            if (string.CompareOrdinal(s, p, "false", 0, 5) == 0) { p += 5; return false; }
            if (string.CompareOrdinal(s, p, "null", 0, 4) == 0) { p += 4; return null; }
            if (string.CompareOrdinal(s, p, "NaN", 0, 3) == 0) { p += 3; return double.NaN; }
            int start = p;
            while (p < s.Length && "+-0123456789.eE".IndexOf(s[p]) >= 0) p++;
            double v;
            if (p == start || !double.TryParse(s.Substring(start, p - start), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                throw new UserError("flp2json.exe returned data this script can't read.");
            return v;
        }

        static string Text(string s, ref int p)
        {
            StringBuilder b = new StringBuilder();
            p++; // opening quote
            while (p < s.Length && s[p] != '"')
            {
                char c = s[p++];
                if (c != '\\' || p >= s.Length) { b.Append(c); continue; }
                char e = s[p++];
                switch (e)
                {
                    case 'n': b.Append('\n'); break;
                    case 't': b.Append('\t'); break;
                    case 'r': b.Append('\r'); break;
                    case 'b': b.Append('\b'); break;
                    case 'f': b.Append('\f'); break;
                    case 'u':
                        if (p + 4 <= s.Length) { b.Append((char)Convert.ToInt32(s.Substring(p, 4), 16)); p += 4; }
                        break;
                    default: b.Append(e); break;
                }
            }
            p++; // closing quote
            return b.ToString();
        }
    }

    // =========================================================================================
    //  Notes -> placements (timing rules)
    // =========================================================================================

    internal sealed class Placement
    {
        public double StartMs, LenMs, Opacity;
        public int Index;                 // 0-based note number on its track (drives alternating effects)
        public int Lane;                  // chord multitrack: voice/lane index (0 = bottom of stack within the part)
        public double SrcMs;              // audio clips: where in the source clip to start (ms of the sample)
        public double Rate = 1;           // audio clips: speed relative to the source clip
        public SourceClip Source;         // which clip to copy (the channel's subclip or the selected clip)
        public int Semis;                 // pitch relative to the root note (0 = as recorded)
        public bool SlideOn;              // Toggle slides: is the slide pose on when this clip starts?
        public readonly List<double> SlideMs = new List<double>(); // slide starts, ms into the clip
    }

    internal static class Planner
    {
        public static readonly string[] LengthNames = { "Off", "1/64", "1/32", "1/16", "1/8", "1/4", "1/2", "1/1 (bar)" };
        static readonly double[] LengthWholeNotes = { 0, 1 / 64.0, 1 / 32.0, 1 / 16.0, 1 / 8.0, 1 / 4.0, 1 / 2.0, 1.0 };
        public static readonly string[] StepNames = { "Until next hit", "Sample length", "1/64", "1/32", "1/16", "1/8", "1/4", "1/2", "1/1 (bar)" };
        public static readonly string[] SlideNames = { "Continue", "Pop", "Toggle", "New clip" };
        public static readonly string[] PitchNames = { "Off", "Shift", "Resample" };
        public const int StepUntilNext = 0, StepSample = 1;
        public const int SlideContinue = 0, SlidePop = 1, SlideToggle = 2, SlideNewClip = 3;
        public const int PitchOff = 0, PitchShift = 1, PitchResample = 2;
        public const int RootLow = 24, RootHigh = 107;   // root choices: C2 .. B8 (FL numbering, 60 = C5)
        static readonly string[] NoteLetters = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };

        public static string KeyName(int key) { return NoteLetters[((key % 12) + 12) % 12] + (key / 12); }

        public static string[] RootNames()
        {
            List<string> l = new List<string>();
            for (int k = RootLow; k <= RootHigh; k++) l.Add(KeyName(k));
            return l.ToArray();
        }

        static long LengthTicks(int index, double quarterTicks)
        {
            if (index <= 0 || index >= LengthWholeNotes.Length) return 0;
            return Math.Max(1, (long)Math.Round(LengthWholeNotes[index] * 4 * quarterTicks));
        }

        sealed class Hit
        {
            public long Start, End;
            public int Vel, Key;
            public bool Step;
            public double SrcMs, SrcEndMs = -1;
            public readonly List<long> Slides = new List<long>();
        }

        /// <summary>
        /// One placement per note start. Chords collapse to one clip (loudest velocity, longest length),
        /// min/max length is applied in note values, and every clip is cut where the next one starts.
        /// Step-sequencer hits take their length from the step setting; slide notes extend the clip
        /// they glide from instead of starting a new one. Audio clips keep their exact playlist span.
        /// Opacity = velocity / loudest velocity in this channel.
        /// </summary>
        public static List<Placement> Build(Song song, Part part, Job job)
        {
            double q = song.QuarterTicks, scale = job.Scale;
            long minT = LengthTicks(job.MinLen, q), maxT = LengthTicks(job.MaxLen, q);
            bool slidesMerge = job.SlideMode != SlideNewClip;

            List<Hit> hits = new List<Hit>();
            List<Note> slideNotes = new List<Note>();
            foreach (Note n in part.Notes)
            {
                if (n.Is(Note.Muted) && !job.IncludeMuted) continue;
                if (!part.Clips && n.Is(Note.Slide) && slidesMerge) { slideNotes.Add(n); continue; }
                Hit last = hits.Count > 0 ? hits[hits.Count - 1] : null;
                // Chord multitrack: keep every simultaneous note as its own hit (lanes assigned later).
                // Default: collapse a chord to one clip (loudest velocity, longest length).
                if (!job.ChordMultitrack && last != null && last.Start == n.Start)
                {
                    if (n.End > last.End) last.End = n.End;
                    if (n.Vel > last.Vel) { last.Vel = n.Vel; last.Key = n.Key; } // a chord pitches to its loudest note
                    last.Step = last.Step && n.Is(Note.Step);
                    continue;
                }
                Hit h = new Hit();
                h.Start = n.Start;
                h.End = n.End;
                h.Vel = n.Vel;
                h.Key = n.Key;
                h.Step = !part.Clips && n.Is(Note.Step);
                h.SrcMs = Math.Max(0, n.SrcMs);
                h.SrcEndMs = n.SrcEndMs;
                hits.Add(h);
            }

            // A slide bends the note sounding when it starts (one starting on the same tick counts).
            // The cue goes where the slide starts, or where its glide lands if it starts with the note.
            foreach (Note n in slideNotes)
            {
                Hit owner = null;
                foreach (Hit h in hits)
                {
                    if (h.Start > n.Start) break;
                    owner = h;
                }
                if (owner == null) continue;
                if (n.End > owner.End) owner.End = n.End;
                owner.Slides.Add(n.Start > owner.Start ? n.Start : n.End);
            }

            // When chord multitrack is on, each simultaneous / overlapping note keeps its full length
            // and is later routed to its own track. Cutting at the next hit would zero-out
            // same-start chord members and truncate true polyphony.
            bool multi = job.ChordMultitrack;

            List<Placement> result = new List<Placement>(hits.Count);
            bool toggled = false;
            for (int i = 0; i < hits.Count; i++)
            {
                Hit h = hits[i];
                long start = h.Start, end = h.End;
                // Next hit that *starts later* (skip same-start chord siblings)
                long nextStart = long.MaxValue;
                for (int j = i + 1; j < hits.Count; j++)
                    if (hits[j].Start > start) { nextStart = hits[j].Start; break; }
                bool hasLater = nextStart < long.MaxValue;
                double sampleMs = -1;     // a fixed length in real ms (step hits set to "Sample length")

                if (h.Step)
                {
                    if (job.StepLen == StepUntilNext)
                    {
                        if (hasLater) end = nextStart;
                        else if (part.SampleMs > 0) sampleMs = part.SampleMs;
                        else end = start + LengthTicks(5, q);
                    }
                    else if (job.StepLen == StepSample && part.SampleMs > 0) sampleMs = part.SampleMs;
                    else end = start + Math.Max(LengthTicks(job.StepLen >= 2 ? job.StepLen - 1 : 3, q), 1);
                }
                else if (!part.Clips)
                {
                    long len = Math.Max(1, end - start);
                    if (minT > 0 && len < minT) len = minT;
                    if (maxT > 0 && len > maxT) len = maxT;
                    end = start + len;
                }
                if (end <= start) end = start + 1;

                Placement pl = new Placement();
                pl.StartMs = song.Tempo.TickToMs(start) * scale;
                double endMs = sampleMs > 0 ? pl.StartMs + sampleMs : song.Tempo.TickToMs(end) * scale;
                // Single-track mode: still end where the next (later) note starts so clips don't stack.
                // Chord multitrack: keep full length — overlaps go to other tracks.
                if (!multi && hasLater) endMs = Math.Min(endMs, song.Tempo.TickToMs(nextStart) * scale);
                pl.LenMs = Math.Max(1, endMs - pl.StartMs);
                pl.Opacity = h.Vel / (double)Math.Max(1, part.MaxVel);
                pl.Index = i;

                if (part.Clips)
                {
                    pl.SrcMs = h.SrcMs;
                    double fullMs = song.Tempo.TickToMs(h.End) * scale - pl.StartMs;
                    double tickMs = (song.Tempo.TickToMs(h.End + 1) - song.Tempo.TickToMs(h.End)) * scale;
                    double span = h.SrcEndMs - h.SrcMs;
                    // FL rounds clip lengths to whole ticks, so only a bigger mismatch means the sample is stretched
                    if (h.SrcEndMs > h.SrcMs && fullMs > 0 && Math.Abs(span - fullMs) > 1.5 * tickMs + 0.5) pl.Rate = span / fullMs;
                }
                if (!part.Clips && job.PitchMode != PitchOff)
                {
                    pl.Semis = Math.Max(-24, Math.Min(24, h.Key - job.Root));
                    if (job.PitchMode == PitchResample) pl.Rate *= Math.Pow(2, pl.Semis / 12.0);
                }
                h.Slides.Sort();
                pl.SlideOn = toggled;
                if (job.SlideMode == SlidePop || job.SlideMode == SlideToggle)
                    foreach (long s in h.Slides)
                    {
                        double at = song.Tempo.TickToMs(s) * scale - pl.StartMs;
                        if (at > 0 && at < pl.LenMs - 1) pl.SlideMs.Add(at);
                    }
                if (h.Slides.Count % 2 == 1) toggled = !toggled;   // Toggle: every slide flips the pose on/off, clip to clip
                result.Add(pl);
            }
            if (job.ChordMultitrack && result.Count > 0)
                AssignChordLanes(result);
            return result;
        }

        /// <summary>
        /// Greedy voice allocation: for each note (in start order), pick the first lane whose
        /// last event has already ended; otherwise open a new lane (chord multitrack).
        /// </summary>
        static void AssignChordLanes(List<Placement> list)
        {
            // Stable order: earlier notes first, then lower pitch — matches typical OH stacking.
            list.Sort(delegate (Placement a, Placement b)
            {
                int c = a.StartMs.CompareTo(b.StartMs);
                if (c != 0) return c;
                return a.Index.CompareTo(b.Index);
            });
            // ends[lane] = absolute end time of the last event placed on that lane (ms)
            List<double> ends = new List<double>();
            for (int i = 0; i < list.Count; i++)
            {
                Placement p = list[i];
                double start = p.StartMs;
                double end = p.StartMs + p.LenMs;
                int lane = -1;
                for (int L = 0; L < ends.Count; L++)
                {
                    // free when last end <= start
                    if (ends[L] <= start + 0.01) { lane = L; break; }
                }
                if (lane < 0)
                {
                    lane = ends.Count;
                    ends.Add(0);
                }
                ends[lane] = end;
                p.Lane = lane;
            }
        }

        /// <summary>Merges several channels onto one track: same-time hits keep the loudest, then re-cut.</summary>
        public static List<Placement> Merge(List<List<Placement>> lists)
        {
            List<Placement> all = new List<Placement>();
            foreach (List<Placement> l in lists) all.AddRange(l);
            all.Sort(delegate (Placement a, Placement b)
            {
                int c = a.StartMs.CompareTo(b.StartMs);
                return c != 0 ? c : b.Opacity.CompareTo(a.Opacity);
            });
            List<Placement> result = new List<Placement>();
            foreach (Placement p in all)
                if (result.Count == 0 || Math.Abs(result[result.Count - 1].StartMs - p.StartMs) > 0.01) result.Add(p);
            for (int i = 0; i < result.Count; i++)
            {
                if (i + 1 < result.Count) result[i].LenMs = Math.Min(result[i].LenMs, result[i + 1].StartMs - result[i].StartMs);
                result[i].Index = i;
            }
            return result;
        }
    }

    // =========================================================================================
    //  Effects: model, presets
    // =========================================================================================

    internal enum Fx { Zoom, Rotate, Move, Flip, Fade, Flash, Hue, HueSteps, Saturation, Contrast, Blur, Negative, Greyscale, Reverse, PanCrop , SemiPanCrop }

    /// <summary>
    /// How the picture sits in the frame: Zoom in % (100 = as is), X/Y in % of the frame (+X right, +Y up),
    /// Angle in degrees (+ = clockwise). The editor draws it the Pan/Crop way, as the camera box.
    /// </summary>
    internal struct Pose
    {
        public double Zoom, X, Y, Angle;

        public Pose(double zoom, double x, double y, double angle) { Zoom = zoom; X = x; Y = y; Angle = angle; }

        public static readonly Pose Identity = new Pose(100, 0, 0, 0);

        public bool IsIdentity { get { return Math.Abs(Zoom - 100) < 1e-6 && X == 0 && Y == 0 && Angle == 0; } }

        public static Pose Lerp(Pose a, Pose b, double t)
        {
            return new Pose(a.Zoom + (b.Zoom - a.Zoom) * t, a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Angle + (b.Angle - a.Angle) * t);
        }

        /// <summary>This pose with "extra" laid on top, w of the way (0 = none, 1 = all of it).</summary>
        public Pose Plus(Pose extra, double w)
        {
            return new Pose(Zoom * (1 + (extra.Zoom / 100 - 1) * w), X + extra.X * w, Y + extra.Y * w, Angle + extra.Angle * w);
        }

        public string Serialize()
        {
            return string.Join(",", new string[] { N(Zoom), N(X), N(Y), N(Angle) });
        }

        public static Pose Parse(string s, Pose fallback)
        {
            try
            {
                string[] f = s.Split(',');
                if (f.Length < 4) return fallback;
                return new Pose(Math.Max(1, D(f[0])), D(f[1]), D(f[2]), D(f[3]));
            }
            catch { return fallback; }
        }

        static string N(double v) { return Math.Round(v, 4).ToString("R", CultureInfo.InvariantCulture); }
        static double D(string s) { return double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture); }
    }

    /// <summary>A Pan/Crop keyframe: a pose at T (0 = note start, 1 = note end).</summary>
    internal sealed class PoseKey
    {
        public double T;
        public Pose P;
        public PoseKey(double t, Pose p) { T = t; P = p; }
    }

    internal sealed class EffectSpec
    {
        public Fx Type;
        public double A, B, C, D;         // numbers; meaning depends on Type
        public int Curve = 1;             // 0 linear, 1 ease out, 2 ease in, 3 smooth
        public int Axis;                  // flip: 0 horizontal, 1 vertical, 2 both, 3 clockwise, 4 counterclockwise
        public int Pattern;               // alternating: 0 notes 2,4,6..  1 notes 1,3,5..  2 every note
        public List<PoseKey> Keys = new List<PoseKey>(); // Pan/Crop keyframes, sorted by T

        /// <summary>Pan/Crop pose at t (0..1) along the note.</summary>
        public Pose PoseAt(double t)
        {
            if (Keys.Count == 0) return Pose.Identity;
            if (t <= Keys[0].T) return Keys[0].P;
            for (int i = 1; i < Keys.Count; i++)
                if (t < Keys[i].T)
                {
                    double span = Keys[i].T - Keys[i - 1].T;
                    return span <= 1e-9 ? Keys[i].P : Pose.Lerp(Keys[i - 1].P, Keys[i].P, (t - Keys[i - 1].T) / span);
                }
            return Keys[Keys.Count - 1].P;
        }

        public void SortKeys() { Keys.Sort(delegate (PoseKey a, PoseKey b) { return a.T.CompareTo(b.T); }); }

        public static EffectSpec Create(Fx type)
        {
            EffectSpec e = new EffectSpec();
            e.Type = type;
            switch (type)
            {
                case Fx.PanCrop:
                    e.Keys.Add(new PoseKey(0, new Pose(115, 0, 0, 0)));
                    e.Keys.Add(new PoseKey(1, Pose.Identity));
                    break;
                case Fx.SemiPanCrop:
                    // Semi-Manual Pan/Crop params:
                    // A=fadeIn%, B=fadeOut%, C=glow%, D=glowBright
                    // Keys[0]: Zoom=startSize, X=HTrans, Y=VTrans, Angle=startRot
                    // Keys[1]: Zoom=endSize, X=endH, Y=endV, Angle=endRot
                    // Curve=size curve, Axis=fadeIn curve, Pattern=fadeOut curve (0 Linear,1 Fast,2 Slow,3 Smooth,4 Sharp)
                    e.A = 0; e.B = 0; e.C = 0; e.D = 100; e.Curve = 3; e.Axis = 0; e.Pattern = 0;
                    e.Keys.Add(new PoseKey(0, new Pose(100, 0, 0, 0)));
                    e.Keys.Add(new PoseKey(1, new Pose(100, 0, 0, 0)));
                    break;
                case Fx.Zoom: e.A = 120; e.B = 100; break;
                case Fx.Rotate: e.A = 15; e.B = 0; break;
                case Fx.Move: e.A = -20; e.B = 0; break;
                case Fx.Fade: e.A = 0; e.B = 40; break;
                case Fx.Flash: e.A = 60; e.B = 40; break;
                case Fx.Hue: e.A = 0; e.B = 360; e.Curve = 0; break;
                case Fx.HueSteps: e.A = 6; break;
                case Fx.Saturation: e.A = 200; e.B = 100; break;
                case Fx.Contrast: e.A = 60; e.B = 0; break;
                case Fx.Blur: e.A = 10; e.B = 0; break;
            }
            return e;
        }

        /// <summary>Does this alternating effect apply to the note with this 0-based index?</summary>
        public bool Hits(int index)
        {
            if (Pattern == 2) return true;
            return Pattern == 1 ? index % 2 == 0 : index % 2 == 1;
        }

        public EffectSpec Clone()
        {
            EffectSpec c = (EffectSpec)MemberwiseClone();
            c.Keys = new List<PoseKey>();
            foreach (PoseKey k in Keys) c.Keys.Add(new PoseKey(k.T, k.P));
            return c;
        }

        public string Serialize()
        {
            List<string> keys = new List<string>();
            foreach (PoseKey k in Keys) keys.Add(Num(k.T) + ":" + k.P.Serialize());
            return string.Join(";", new string[] {
                Type.ToString(), Num(A), Num(B), Num(C), Num(D),
                Curve.ToString(CultureInfo.InvariantCulture), Axis.ToString(CultureInfo.InvariantCulture), Pattern.ToString(CultureInfo.InvariantCulture),
                string.Join("|", keys.ToArray()) });
        }

        public static EffectSpec Parse(string s)
        {
            try
            {
                string[] f = s.Split(';');
                EffectSpec e = Create((Fx)Enum.Parse(typeof(Fx), f[0].Trim(), true));
                if (f.Length > 4) { e.A = Dbl(f[1]); e.B = Dbl(f[2]); e.C = Dbl(f[3]); e.D = Dbl(f[4]); }
                if (f.Length > 7) { e.Curve = Clamp(int.Parse(f[5], CultureInfo.InvariantCulture), 0, 3); e.Axis = Clamp(int.Parse(f[6], CultureInfo.InvariantCulture), 0, 4); e.Pattern = Clamp(int.Parse(f[7], CultureInfo.InvariantCulture), 0, 2); }
                if (f.Length > 8 && f[8].Length > 0)
                {
                    e.Keys.Clear();
                    foreach (string k in f[8].Split('|'))
                    {
                        int c = k.IndexOf(':');
                        if (c > 0) e.Keys.Add(new PoseKey(Math.Max(0, Math.Min(1, Dbl(k.Substring(0, c)))), Pose.Parse(k.Substring(c + 1), Pose.Identity)));
                    }
                    e.SortKeys();
                }
                return e;
            }
            catch { return null; }
        }

        static string Num(double v) { return v.ToString("R", CultureInfo.InvariantCulture); }
        static double Dbl(string s) { return double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture); }
        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }
    }

    internal static class FxInfo
    {
        public static readonly string[] GroupNames = { "MOTION", "COLOR", "LIGHT && TIME" }; // "&&" shows a single "&" in menus
        public static readonly Fx[][] Groups = {
            new Fx[] { Fx.PanCrop, Fx.SemiPanCrop, Fx.Zoom, Fx.Rotate, Fx.Move, Fx.Flip },
            new Fx[] { Fx.Hue, Fx.HueSteps, Fx.Saturation, Fx.Contrast, Fx.Negative, Fx.Greyscale },
            new Fx[] { Fx.Flash, Fx.Fade, Fx.Blur, Fx.Reverse } };

        public static string Name(Fx t)
        {
            switch (t)
            {
                case Fx.Hue: return "Hue shift";
                case Fx.HueSteps: return "Hue steps";
                case Fx.PanCrop: return "Pan/Crop";
                case Fx.SemiPanCrop: return "Semi-Manual Pan/Crop";
                default: return t.ToString();
            }
        }

        /// <summary>Short description shown beside the name in the "+ Add effect" menu.</summary>
        public static string Short(Fx t)
        {
            switch (t)
            {
                case Fx.PanCrop: return "draw keyframes, like VEGAS Pan/Crop";
                case Fx.SemiPanCrop: return "fade, glow, size, rotation, X/Y shift over each note";
                case Fx.Zoom: return "scale in or out over each note";
                case Fx.Rotate: return "turn over each note";
                case Fx.Move: return "slide over each note";
                case Fx.Flip: return "mirror per note, or cycle round";
                case Fx.Fade: return "fade each clip in / out";
                case Fx.Flash: return "bright hit that fades away";
                case Fx.Hue: return "color sweep over each note";
                case Fx.HueSteps: return "new color on every note";
                case Fx.Saturation: return "color punch over each note";
                case Fx.Contrast: return "contrast punch over each note";
                case Fx.Blur: return "blur that clears over each note";
                case Fx.Negative: return "invert colors on a note pattern";
                case Fx.Greyscale: return "black and white on a note pattern";
                case Fx.Reverse: return "play backwards on a note pattern";
            }
            return "";
        }

        public static string Hint(Fx t)
        {
            switch (t)
            {
                case Fx.PanCrop: return "Keyframed camera box over each note, set by dragging like VEGAS Pan/Crop. Stacks with Zoom / Rotate / Move.";
                case Fx.SemiPanCrop: return "Parametric motion over each note: fade in/out, glow, start and end size, rotation, and horizontal / vertical shift, with easing curves.";
                case Fx.Zoom: return "Scales each clip from one size to another over its note (100% = normal).";
                case Fx.Rotate: return "Rotates each clip over its note. Positive = clockwise.";
                case Fx.Move: return "Slides each clip, in % of the frame. X: + is right. Y: + is up.";
                case Fx.Flip: return "Horizontal / Vertical / Both mirror on a note pattern. Clockwise / Counterclockwise cycle through 4 flips, one step per note.";
                case Fx.Fade: return "Fades each clip in/out, as % of its length.";
                case Fx.Flash: return "Brightness flash at the start of each note that decays away.";
                case Fx.Hue: return "Rotates the hue over each note (VEGAS HSL Adjust).";
                case Fx.HueSteps: return "Each new note jumps further round the color wheel.";
                case Fx.Saturation: return "Animates saturation over each note (100% = normal).";
                case Fx.Contrast: return "Animates contrast over each note (0 = normal).";
                case Fx.Blur: return "Gaussian blur that animates over each note.";
                case Fx.Negative: return "Inverts colors on a note pattern.";
                case Fx.Greyscale: return "Black & white on a note pattern.";
                case Fx.Reverse: return "Plays clips backwards on a note pattern (ping-pong).";
            }
            return "";
        }
    }

    internal sealed class Settings
    {
        public string LastFlp = "", Arrangement = "", Language = "English", ThemeName = "Light";
        public int StartMode, Destination, MinLen, MaxLen, LongMode, StepLen, SlideMode, PitchMode, Root = 60, Tab;
        public Pose SlidePose = new Pose(112, 0, 0, 0);
        public double SlideEaseMs = 150;
        public string CustomStart = "0:00.000";
        public bool Velocity = true, IncludeMuted, Audio = true, ChordMultitrack;
        public TrackMotionSpec TrackMotion = new TrackMotionSpec();
        public string Preset = "";
        public int WinW, WinH;            // 96-dpi units
        public readonly List<string> Checked = new List<string>();
        public readonly List<EffectSpec> Effects = new List<EffectSpec>();

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Sunviz"); } }
        static string FilePath { get { return Path.Combine(Dir, "settings.txt"); } }
        static string PresetDir { get { return Path.Combine(Dir, "Presets"); } }
        const string PresetExt = ".preset";

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1);
                    switch (k)
                    {
                        case "flp": s.LastFlp = v; break;
                        case "language": s.Language = v; break;
                        case "theme": s.ThemeName = v; break;
                        case "arrangement": s.Arrangement = v; break;
                        case "stepLength": s.StepLen = Int(v, 0, Planner.StepNames.Length - 1); break;
                        case "slides": s.SlideMode = Int(v, 0, Planner.SlideNames.Length - 1); break;
                        case "pitch": s.PitchMode = Int(v, 0, Planner.PitchNames.Length - 1); break;
                        case "slidePose": s.SlidePose = Pose.Parse(v, s.SlidePose); break;
                        case "slideEase": s.SlideEaseMs = Int(v, 0, 5000); break;
                        case "tab": s.Tab = Int(v, 0, 3); break;
                        case "root": s.Root = Int(v, Planner.RootLow, Planner.RootHigh); break;
                        case "muted": s.IncludeMuted = v.Trim() == "1"; break;
                        case "audio": s.Audio = v.Trim() != "0"; break;
                        case "start": s.StartMode = Int(v, 0, 2); break;
                        case "customStart": s.CustomStart = v; break;
                        case "destination": s.Destination = Int(v, 0, 1); break;
                        case "minLength": s.MinLen = Int(v, 0, Planner.LengthNames.Length - 1); break;
                        case "maxLength": s.MaxLen = Int(v, 0, Planner.LengthNames.Length - 1); break;
                        case "longNotes": s.LongMode = Int(v, 0, 2); break;
                        case "velocity": s.Velocity = v.Trim() != "0"; break;
                        case "chords": s.ChordMultitrack = v.Trim() == "1"; break;
                        case "trackMotion": s.TrackMotion = TrackMotionSpec.Parse(v); break;
                        case "preset": s.Preset = v; break;
                        case "size": { string[] wh = v.Split('x'); if (wh.Length == 2) { s.WinW = Int(wh[0], 0, 10000); s.WinH = Int(wh[1], 0, 10000); } break; }
                        case "checked": s.Checked.Add(v); break;
                        case "fx": { EffectSpec e = EffectSpec.Parse(v); if (e != null) s.Effects.Add(e); break; }
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                List<string> l = new List<string>();
                l.Add("flp=" + LastFlp);
                l.Add("language=" + Language);
                l.Add("theme=" + ThemeName);
                l.Add("arrangement=" + Arrangement);
                l.Add("stepLength=" + StepLen);
                l.Add("slides=" + SlideMode);
                l.Add("pitch=" + PitchMode);
                l.Add("slidePose=" + SlidePose.Serialize());
                l.Add("slideEase=" + (int)Math.Round(SlideEaseMs));
                l.Add("tab=" + Tab);
                l.Add("root=" + Root);
                l.Add("muted=" + (IncludeMuted ? "1" : "0"));
                l.Add("audio=" + (Audio ? "1" : "0"));
                l.Add("start=" + StartMode);
                l.Add("customStart=" + CustomStart);
                l.Add("destination=" + Destination);
                l.Add("minLength=" + MinLen);
                l.Add("maxLength=" + MaxLen);
                l.Add("longNotes=" + LongMode);
                l.Add("velocity=" + (Velocity ? "1" : "0"));
                l.Add("chords=" + (ChordMultitrack ? "1" : "0"));
                l.Add("trackMotion=" + TrackMotion.Serialize());
                l.Add("preset=" + Preset);
                if (WinW > 0 && WinH > 0) l.Add("size=" + WinW + "x" + WinH);
                foreach (string c in Checked) l.Add("checked=" + c);
                foreach (EffectSpec e in Effects) l.Add("fx=" + e.Serialize());
                string tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllLines(tmp, l.ToArray(), Encoding.UTF8);
                if (File.Exists(FilePath))
                {
                    string backup = FilePath + ".bak";
                    try { if (File.Exists(backup)) File.Delete(backup); } catch { }
                    try { File.Replace(tmp, FilePath, backup, true); }
                    catch { File.Copy(tmp, FilePath, true); File.Delete(tmp); }
                }
                else File.Move(tmp, FilePath);
            }
            catch { }
        }

        static int Int(string v, int lo, int hi)
        {
            int x;
            if (!int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out x)) return lo;
            return x < lo ? lo : x > hi ? hi : x;
        }

        // ---- presets: one small text file per preset ----

        public static List<string> PresetNames()
        {
            List<string> names = new List<string>();
            try
            {
                if (Directory.Exists(PresetDir))
                    foreach (string f in Directory.GetFiles(PresetDir, "*" + PresetExt))
                        names.Add(Path.GetFileNameWithoutExtension(f));
            }
            catch { }
            names.Sort(StringComparer.CurrentCultureIgnoreCase);
            return names;
        }

        public static string CleanName(string name)
        {
            if (name == null) return "";
            StringBuilder b = new StringBuilder();
            foreach (char c in name.Trim())
                if (Array.IndexOf(Path.GetInvalidFileNameChars(), c) < 0 && "\\/:*?\"<>|".IndexOf(c) < 0) b.Append(c);
            return b.ToString().Trim().TrimEnd('.');
        }

        static string PresetPath(string name)
        {
            string safe = CleanName(name);
            if (string.IsNullOrWhiteSpace(safe)) throw new UserError("Enter a valid preset name.");
            return Path.Combine(PresetDir, safe + PresetExt);
        }

        public static bool PresetExists(string name)
        {
            try { return !string.IsNullOrWhiteSpace(name) && File.Exists(PresetPath(name)); }
            catch { return false; }
        }

        public static List<EffectSpec> LoadPreset(string name)
        {
            List<EffectSpec> list = new List<EffectSpec>();
            string path = PresetPath(name);
            if (!File.Exists(path)) throw new UserError("The selected preset no longer exists.");
            foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
            {
                if (!line.StartsWith("fx=", StringComparison.Ordinal)) continue;
                EffectSpec e = EffectSpec.Parse(line.Substring(3));
                if (e != null) list.Add(e);
            }
            return list;
        }

        public static void SavePreset(string name, List<EffectSpec> effects)
        {
            string path = PresetPath(name);
            Directory.CreateDirectory(PresetDir);
            List<string> l = new List<string>();
            foreach (EffectSpec e in effects) if (e != null) l.Add("fx=" + e.Serialize());
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(tmp, l.ToArray(), Encoding.UTF8);
                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, null, true); }
                    catch { File.Copy(tmp, path, true); File.Delete(tmp); }
                }
                else File.Move(tmp, path);
            }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
        }

        public static void DeletePreset(string name)
        {
            string p = PresetPath(name);
            if (File.Exists(p)) File.Delete(p);
        }
    }

    // =========================================================================================
    //  Generation (all VEGAS edits happen here, inside one undo step)
    // =========================================================================================

    internal sealed class Plugins
    {
        public PlugInNode Hsl, BrightContrast, Blur, Invert, BlackWhite;

        public static Plugins Resolve(Vegas vegas, Job job)
        {
            Plugins p = new Plugins();
            List<string> missing = new List<string>();
            if (job.Get(Fx.Hue) != null || job.Get(Fx.HueSteps) != null || job.Get(Fx.Saturation) != null)
                p.Hsl = Need(vegas, "hsladjust", "HSL Adjust", missing);
            if (job.Get(Fx.Contrast) != null || job.Get(Fx.Flash) != null || SemiNeedsGlow(job))
                p.BrightContrast = Need(vegas, "brightnessandcontrast", "Brightness and Contrast", missing);
            if (job.Get(Fx.Blur) != null) p.Blur = Need(vegas, "gaussianblur", "Gaussian Blur", missing);
            if (job.Get(Fx.Negative) != null) p.Invert = Need(vegas, "invert", "Invert", missing);
            if (job.Get(Fx.Greyscale) != null) p.BlackWhite = Need(vegas, "blackandwhite", "Black and White", missing);
            if (missing.Count > 0)
                throw new UserError("These built-in VEGAS video effects couldn't be found:\n\n  " +
                    string.Join("\n  ", missing.ToArray()) + "\n\nRemove the effects that use them and try again.");
            return p;
        }

        static bool SemiNeedsGlow(Job job)
        {
            EffectSpec s = job.Get(Fx.SemiPanCrop);
            return s != null && Math.Abs(s.C) > 1e-9;
        }

        static PlugInNode Need(Vegas vegas, string id, string name, List<string> missing)
        {
            PlugInNode n = Find(vegas.VideoFX, id, name);
            if (n == null) missing.Add("VEGAS " + name);
            return n;
        }

        static PlugInNode Find(PlugInNode root, string id, string name)
        {
            if (root == null) return null;
            string[] ids = { "{Svfx:com.vegascreativesoftware:" + id + "}", "{Svfx:com.sonycreativesoftware:" + id + "}" };
            foreach (string uid in ids)
            {
                try { PlugInNode n = root.FindChildByUniqueID(uid); if (n != null) return n; } catch { }
            }
            string[] names = { "VEGAS " + name, name, "Sony " + name };
            foreach (string nm in names)
            {
                try { PlugInNode n = root.FindChildByName(nm); if (n != null) return n; } catch { }
            }
            return null;
        }
    }

    internal static class Generator
    {
        public const int Extend = 0, Freeze = 1, Stretch = 2;

        public static void Run(Vegas vegas, Job job)
        {
            if (job.Parts.Count == 0) return;
            if (!job.NewTracks && job.Target == null) throw new UserError("Select a video track to place the clips on.");
            foreach (Part part in job.Parts)
                if (job.SourceFor(part) == null)
                    throw new UserError("“" + part.Name + "” has no clip.\n\nSelect a clip on the timeline, or name a Project Media subclip after it.");
            Plugins fx = Plugins.Resolve(vegas, job);

            // Plan everything first so nothing is touched if the plan is empty.
            List<List<Placement>> plans = new List<List<Placement>>();
            List<string> names = new List<string>();
            List<List<Placement>> each = new List<List<Placement>>();
            foreach (Part part in job.Parts)
            {
                List<Placement> l = Planner.Build(job.Song, part, job);
                foreach (Placement p in l) p.Source = job.SourceFor(part);
                each.Add(l);
            }
            if (job.NewTracks)
            {
                if (job.ChordMultitrack)
                {
                    // One video track per polyphony lane (higher lanes above lower ones).
                    // Lane 0 = first voice, lane N = top of stack → insert high lanes first so they end up above.
                    for (int pi = 0; pi < job.Parts.Count; pi++)
                    {
                        List<Placement> all = each[pi];
                        if (all.Count == 0) continue;
                        int maxLane = 0;
                        foreach (Placement p in all) if (p.Lane > maxLane) maxLane = p.Lane;
                        for (int lane = maxLane; lane >= 0; lane--)
                        {
                            List<Placement> voice = new List<Placement>();
                            int idx = 0;
                            foreach (Placement p in all)
                            {
                                if (p.Lane != lane) continue;
                                p.Index = idx++;
                                voice.Add(p);
                            }
                            if (voice.Count == 0) continue;
                            // Keep chronological order within the lane for alternating effects / playback
                            voice.Sort(delegate (Placement a, Placement b) { return a.StartMs.CompareTo(b.StartMs); });
                            for (int vi = 0; vi < voice.Count; vi++) voice[vi].Index = vi;
                            plans.Add(voice);
                            string suffix = maxLane > 0 ? " [" + (lane + 1) + "/" + (maxLane + 1) + "]" : "";
                            names.Add(job.Parts[pi].Label + suffix);
                        }
                    }
                }
                else
                {
                    plans.AddRange(each);
                    foreach (Part part in job.Parts) names.Add(part.Label);
                }
            }
            else
            {
                plans.Add(Planner.Merge(each));
                names.Add(null);
            }
            int total = 0;
            foreach (List<Placement> l in plans) total += l.Count;
            if (total == 0) throw new UserError("The selected channels have no notes" + (job.IncludeMuted ? "." : " that aren't muted."));
            bool audio = false;
            foreach (Part part in job.Parts) audio |= job.Audio && job.SourceFor(part).HasAudio;
            SourceClip anchor = job.Default;
            if (anchor == null || anchor.Track == null)
                foreach (Part part in job.Parts) if (job.SourceFor(part).Track != null) { anchor = job.SourceFor(part); break; }

            IntPtr main = Native.VegasHandle();
            ProgressWindow progress = new ProgressWindow(total);
            try
            {
                Native.Enable(main, false);       // keep the timeline still while we work
                progress.Show(Native.VegasWindow());
                progress.Refresh();
                using (UndoBlock undo = new UndoBlock("Sunviz"))
                {
                    int insertAt = 0; // Sunviz always inserts generated video tracks at the very top of the VEGAS track stack.
                    for (int i = 0; i < plans.Count && !progress.Cancelled; i++)
                    {
                        VideoTrack track = job.Target;
                        if (job.NewTracks)
                        {
                            track = new VideoTrack(vegas.Project, insertAt++, names[i]);
                            vegas.Project.Tracks.Add(track);
                        }
                        try
                        {
                            int fw = 1920, fh = 1080;
                            try { fw = vegas.Project.Video.Width; fh = vegas.Project.Video.Height; } catch { }
                            TrackMotionSpec.VegasApp = vegas;
                            if (job.TrackMotion != null) job.TrackMotion.ApplyTo(track, fw, fh);
                        }
                        catch { }
                        AudioTrack audioTrack = null;
                        if (audio)
                        {
                            // its own audio track right below the video track
                            int at = job.NewTracks ? insertAt++ : track.Index + 1;
                            audioTrack = new AudioTrack(vegas.Project, at, job.NewTracks ? names[i] : track.Name);
                            vegas.Project.Tracks.Add(audioTrack);
                        }
                        foreach (Placement p in plans[i])
                        {
                            VideoEvent ev = Place(track, p.Source, p, job, fx);
                            if (audioTrack != null && p.Source.HasAudio)
                            {
                                AudioEvent ae = p.Source.CreateAudio(audioTrack, ev);
                                Pitch(ae, p, job);
                                TrackEventGroup g = new TrackEventGroup(vegas.Project);
                                vegas.Project.Groups.Add(g);
                                g.Add(ev);
                                g.Add(ae);
                            }
                            if (progress.Step()) break;
                        }
                    }
                }
            }
            finally
            {
                Native.Enable(main, true);
                progress.Close();
                progress.Dispose();
            }
        }

        static Timecode Ms(double ms) { return Timecode.FromMilliseconds(ms); }

        static VideoEvent Place(VideoTrack track, SourceClip src, Placement pl, Job job, Plugins plugins)
        {
            double len = pl.LenMs;
            VideoEvent ev = src.Create(track, Ms(job.StartMs + pl.StartMs), Ms(len));
            ev.Selected = false;
            ev.FadeIn.Length = Ms(0);
            ev.FadeOut.Length = Ms(0);

            // ---- audio clip: start where the FL clip starts inside the sample, at the clip's speed ----
            bool chopped = pl.SrcMs > 0 || Math.Abs(pl.Rate - 1) > 1e-9;
            if (Math.Abs(pl.Rate - 1) > 1e-9) SetRate(ev, src.Rate * pl.Rate, Ms(len));
            if (pl.SrcMs > 0 && ev.ActiveTake != null) ev.ActiveTake.Offset = ev.ActiveTake.Offset + Ms(pl.SrcMs * src.Rate);

            // ---- note longer than the clip ----
            double rate = ev.PlaybackRate;
            double left = (src.LengthMs - pl.SrcMs) / pl.Rate;  // timeline ms until the source runs out
            double freezeAt = -1;                 // event time where the clip's last frame is reached
            if (len > left + 0.5)
            {
                if (job.LongMode == Freeze || (chopped && job.LongMode == Stretch)) freezeAt = Math.Max(1, left);
                else if (job.LongMode == Stretch)
                {
                    SetRate(ev, src.MediaSpanMs / len, Ms(len));
                    rate = ev.PlaybackRate;       // VEGAS clamps (usually to 0.25x); hold the last frame after that
                    double reach = src.MediaSpanMs / rate;
                    if (reach < len - 0.5) freezeAt = reach;
                }
            }

            EffectSpec reverse = job.Get(Fx.Reverse);
            if (reverse != null && reverse.Hits(pl.Index)) Speed.Reverse(ev, freezeAt >= 0 ? freezeAt : len, rate, freezeAt);
            else if (freezeAt >= 0) Speed.Freeze(ev, freezeAt);

            // ---- velocity -> opacity (loudest note of the channel = 100%) ----
            double opacity = job.Velocity ? pl.Opacity : 1.0;
            ev.FadeIn.Gain = (float)Math.Max(0.0, Math.Min(1.0, src.Gain * opacity));

            EffectSpec fade = job.Get(Fx.Fade);
            if (fade != null)
            {
                double a = Clamp(fade.A, 0, 100), b = Clamp(fade.B, 0, 100);
                if (a + b > 100) { double k = 100 / (a + b); a *= k; b *= k; }
                ev.FadeIn.Length = Ms(len * a / 100);
                ev.FadeOut.Length = Ms(len * b / 100);
            }

            Motion.Apply(ev, len, job, pl);
            Looks.Apply(ev, len, job, pl.Index, plugins);
            return ev;
        }

        public static double Clamp(double v, double lo, double hi) { return v < lo ? lo : v > hi ? hi : v; }

        /// <summary>
        /// Shift: élastique pitch shift, length untouched. Resample: the speed change already made the
        /// note's pitch, so "lock to stretch" lets the audio's pitch follow its rate like a tape.
        /// </summary>
        static void Pitch(AudioEvent ae, Placement p, Job job)
        {
            try
            {
                if (p.Semis == 0 || job.PitchMode == Planner.PitchOff) return;
                ae.Method = TimeStretchPitchShift.Elastique;
                ae.ElastiqueAttribute = ElastiqueStretchAttributes.Pro;
                if (job.PitchMode == Planner.PitchShift)
                {
                    ae.PitchLock = false;
                    ae.PitchSemis = p.Semis;
                }
                else ae.PitchLock = true;
            }
            catch { } // pitch is a nicety; never stop the run over it
        }

        /// <summary>
        /// Changes an event's speed and keeps it starting on the same source frame. AdjustPlaybackRate
        /// rescales the take offset (a subclip 24 s into its file played from 71 s at 0.34x), so put it back.
        /// </summary>
        public static void SetRate(TrackEvent ev, double rate, Timecode length)
        {
            List<Timecode> offsets = new List<Timecode>();
            foreach (Take t in ev.Takes) offsets.Add(t.Offset);
            ev.AdjustPlaybackRate(rate, true);
            ev.Length = length;
            for (int i = 0; i < offsets.Count && i < ev.Takes.Count; i++) ev.Takes[i].Offset = offsets[i];
        }
    }

    /// <summary>Velocity-envelope tricks: hold the last frame, play backwards.</summary>
    internal static class Speed
    {
        static Envelope Velocity(VideoEvent ev)
        {
            Envelope env = ev.Envelopes.FindByType(EnvelopeType.Velocity);
            if (env == null)
            {
                env = new Envelope(EnvelopeType.Velocity);
                ev.Envelopes.Add(env);
            }
            env.Points.Clear();
            return env;
        }

        static void Point(Envelope env, double ms, double y)
        {
            Timecode t = Timecode.FromMilliseconds(ms);
            EnvelopePoint p = env.Points.GetPointAtX(t);
            if (p == null) env.Points.Add(new EnvelopePoint(t, y, CurveType.None));
            else { p.Y = y; p.Curve = CurveType.None; }
        }

        public static void Freeze(VideoEvent ev, double atMs)
        {
            Envelope env = Velocity(ev);
            env.Points[0].Y = 1;
            env.Points[0].Curve = CurveType.None;
            Point(env, atMs, 0);
        }

        /// <summary>Starts at the last frame that would have played and runs backwards to the clip start.</summary>
        public static void Reverse(VideoEvent ev, double playedMs, double rate, double freezeAt)
        {
            Take take = ev.ActiveTake;
            if (take == null) return;
            take.Offset = take.Offset + Timecode.FromMilliseconds(playedMs * rate);
            Envelope env = Velocity(ev);
            env.Points[0].Y = -1;
            env.Points[0].Curve = CurveType.None;
            if (freezeAt > 0) Point(env, freezeAt, 0);
        }
    }

    /// <summary>Zoom / rotate / move / flip through event Pan/Crop keyframes.</summary>
    internal static class Motion
    {
        /// <summary>
        /// Builds the clip's Pan/Crop keyframes from three layers: the Zoom / Rotate / Move effects (start -> end),
        /// the Pan/Crop effect's own keyframes, and the slide pose (Pop: jump in and settle back; Toggle: switch
        /// on/off at every slide). Each keyframe gets the exact combined pose; VEGAS interpolates between them.
        /// </summary>
        public static void Apply(VideoEvent ev, double len, Job job, Placement pl)
        {
            EffectSpec zoom = job.Get(Fx.Zoom), rot = job.Get(Fx.Rotate), move = job.Get(Fx.Move), flip = job.Get(Fx.Flip), pan = job.Get(Fx.PanCrop);
            EffectSpec semi = job.Get(Fx.SemiPanCrop);
            // Semi-Manual applies parametric ScaleBy/MoveBy/RotateBy + fades on the clip.
            // Applied first on the default keyframe(s); Zoom/Rotate/Move/Pan still stack on top if present.
            if (semi != null)
                ApplySemiPanCrop(ev, len, semi);
            bool flipH, flipV;
            FlipState(flip, pl.Index, out flipH, out flipV);
            List<double> slides = pl.SlideMs;
            bool pop = job.SlideMode == Planner.SlidePop && slides.Count > 0;
            bool toggle = job.SlideMode == Planner.SlideToggle && (slides.Count > 0 || pl.SlideOn);
            if (job.SlidePose.IsIdentity) pop = toggle = false;
            if (zoom == null && rot == null && move == null && pan == null && !flipH && !flipV && !pop && !toggle) return;

            double z0 = zoom != null ? zoom.A : 100, z1 = zoom != null ? zoom.B : 100;
            double r0 = rot != null ? rot.A : 0, r1 = rot != null ? rot.B : 0;
            double x0 = 0, x1 = 0, y0 = 0, y1 = 0;
            if (move != null) { x0 = move.A; x1 = move.B; y0 = move.C; y1 = move.D; }
            bool animated = z0 != z1 || r0 != r1 || x0 != x1 || y0 != y1;
            int curve = 0;
            if (zoom != null && z0 != z1) curve = zoom.Curve;
            else if (rot != null && r0 != r1) curve = rot.Curve;
            else if (move != null) curve = move.Curve;

            // keyframe times (ms into the clip) and the type of the segment each one starts
            SortedDictionary<double, VideoKeyframeType> times = new SortedDictionary<double, VideoKeyframeType>();
            times[0] = KeyType(curve);
            if (animated || pan != null || pop || toggle) Mark(times, len, VideoKeyframeType.Linear);
            if (pan != null)
                foreach (PoseKey k in pan.Keys) Mark(times, k.T * len, KeyType(pan.Curve));
            double ease = Math.Max(1, job.SlideEaseMs);
            for (int i = 0; i < slides.Count && (pop || toggle); i++)
            {
                double s = slides[i], until = i + 1 < slides.Count ? slides[i + 1] : len;
                double e = Math.Max(1, Math.Min(ease, (until - s) * 0.8));
                if (pop)
                {
                    if (s - 1 > 0) Mark(times, s - 1, VideoKeyframeType.Linear);   // 1 ms jump into the pose...
                    Mark(times, s, VideoKeyframeType.Fast);                          // ...then ease back out of it
                }
                else Mark(times, s, VideoKeyframeType.Smooth);                     // glide to the other state
                Mark(times, Math.Min(len, s + e), VideoKeyframeType.Linear);
            }

            VideoMotionKeyframes keys = ev.VideoMotion.Keyframes;
            // Added before transforming, so they start from the clip's own framing.
            foreach (double at in times.Keys) AddKey(keys, at);
            foreach (VideoMotionKeyframe k in keys)
            {
                double at = k.Position.ToMilliseconds();
                double t = len > 0 ? Generator.Clamp(at / len, 0, 1) : 0;
                Pose p = new Pose(Lerp(z0, z1, t), Lerp(x0, x1, t), Lerp(y0, y1, t), Lerp(r0, r1, t));
                if (pan != null) p = p.Plus(pan.PoseAt(t), 1);
                if (pop || toggle) p = p.Plus(job.SlidePose, SlideWeight(at, slides, pop, pl.SlideOn, ease, len));
                Transform(k, flipH, flipV, p.Zoom, p.Angle, p.X, p.Y);
                VideoKeyframeType type;
                if (times.TryGetValue(Snap(times, at), out type)) k.Type = type;
            }
        }

        /// <summary>0..1: how much of the slide pose shows at this moment.</summary>
        static double SlideWeight(double at, List<double> slides, bool pop, bool startOn, double ease, double len)
        {
            if (pop)
            {
                double w = 0;
                for (int i = 0; i < slides.Count; i++)
                {
                    double s = slides[i], until = i + 1 < slides.Count ? slides[i + 1] : len;
                    double e = Math.Max(1, Math.Min(ease, (until - s) * 0.8));
                    if (at >= s - 0.01 && at < s + e) w = Math.Max(w, 1 - (at - s) / e);
                }
                return Math.Max(0, Math.Min(1, w));
            }
            double state = startOn ? 1 : 0;
            for (int i = 0; i < slides.Count; i++)
            {
                double s = slides[i], until = i + 1 < slides.Count ? slides[i + 1] : len;
                double e = Math.Max(1, Math.Min(ease, (until - s) * 0.8));
                if (at >= s + e - 0.01) { state = 1 - state; continue; }
                if (at > s) return state + ((1 - state) - state) * (at - s) / e;
                break;
            }
            return state;
        }

        static void Mark(SortedDictionary<double, VideoKeyframeType> times, double ms, VideoKeyframeType type)
        {
            double at = Snap(times, ms);
            times[at] = type;
        }

        static double Snap(SortedDictionary<double, VideoKeyframeType> times, double ms)
        {
            foreach (double t in times.Keys) if (Math.Abs(t - ms) < 0.5) return t;
            return ms;
        }

        static void AddKey(VideoMotionKeyframes keys, double ms)
        {
            foreach (VideoMotionKeyframe k in keys)
                if (Math.Abs(k.Position.ToMilliseconds() - ms) < 0.5) return;
            keys.Add(new VideoMotionKeyframe(Timecode.FromMilliseconds(ms)));
        }

        static double Lerp(double a, double b, double t) { return a + (b - a) * t; }

        /// <summary>
        /// Horizontal / Vertical / Both follow the note pattern. Clockwise and Counterclockwise step through
        /// four states, one per note, for CW / CCW flip:
        ///   Clockwise:        normal, vertical, both, horizontal, ...
        ///   Counterclockwise: normal, horizontal, both, vertical, ...
        /// </summary>
        public static void FlipState(EffectSpec flip, int index, out bool h, out bool v)
        {
            h = v = false;
            if (flip == null) return;
            if (flip.Axis >= 3)
            {
                int step = index % 4;
                bool cw = flip.Axis == 3;
                h = cw ? (step == 2 || step == 3) : (step == 1 || step == 2);
                v = cw ? (step == 1 || step == 2) : (step == 2 || step == 3);
                return;
            }
            if (!flip.Hits(index)) return;
            h = flip.Axis != 1;
            v = flip.Axis != 0;
        }

        /// <summary>
        /// Pan/Crop moves the "camera" box, so everything is inverted: a smaller box = bigger picture.
        /// Directions are measured along the box's own axes so they stay right when flipped.
        /// </summary>
        /// <summary>
        /// Semi-Manual Pan/Crop: create the end keyframe first (identity bounds), then
        /// ScaleBy / MoveBy / RotateBy on start and end keys.
        /// </summary>
        static void ApplySemiPanCrop(VideoEvent ev, double len, EffectSpec semi)
        {
            if (ev == null || semi == null) return;
            Pose start = (semi.Keys != null && semi.Keys.Count > 0) ? semi.Keys[0].P : new Pose(100, 0, 0, 0);
            Pose end = (semi.Keys != null && semi.Keys.Count > 1) ? semi.Keys[semi.Keys.Count - 1].P : start;
            double startSize = start.Zoom, endSize = end.Zoom;
            double startH = start.X, endH = end.X, startV = start.Y, endV = end.Y;
            double startRot = start.Angle, endRot = end.Angle;

            bool twoKeys = Math.Abs(startSize - endSize) > 1e-6
                || Math.Abs(startRot - endRot) > 1e-6
                || Math.Abs(startH - endH) > 1e-6
                || Math.Abs(startV - endV) > 1e-6;

            VideoMotionKeyframes kfs = ev.VideoMotion.Keyframes;
            if (kfs == null || kfs.Count == 0) return;
            VideoMotionKeyframe key0 = kfs[0];

            // Create the end key BEFORE transforming key0, so it inherits the unscaled media bounds
            // Create end key before transforming start, otherwise ScaleBy compounds on a copy of key0.
            VideoMotionKeyframe key1 = null;
            if (twoKeys)
            {
                key1 = new VideoMotionKeyframe(Timecode.FromMilliseconds(Math.Max(1, len)));
                kfs.Add(key1);
            }

            float width = key0.BottomRight.X - key0.TopLeft.X;
            float height = key0.BottomRight.Y - key0.TopLeft.Y;
            if (Math.Abs(width) < 1e-3) width = key0.BottomRight.X;
            if (Math.Abs(height) < 1e-3) height = key0.BottomRight.Y;

            ApplyOhMotionKey(key0, startSize, startH, startV, startRot, width, height);
            key0.Type = OhKeyframeType(semi.Curve);
            if (key1 != null)
                ApplyOhMotionKey(key1, endSize, endH, endV, endRot, width, height);

            // Fade in / out as % of clip length
            try
            {
                double fadeIn = Math.Max(0, Math.Min(100, semi.A));
                double fadeOut = Math.Max(0, Math.Min(100, semi.B));
                if (fadeIn > 0)
                {
                    ev.FadeIn.Length = Timecode.FromMilliseconds(len * fadeIn / 100.0);
                    try { ev.FadeIn.Curve = OhCurveType(semi.Axis); } catch { }
                }
                if (fadeOut > 0)
                {
                    ev.FadeOut.Length = Timecode.FromMilliseconds(len * fadeOut / 100.0);
                    try { ev.FadeOut.Curve = OhCurveType(semi.Pattern); } catch { }
                }
            }
            catch { }
        }

        static void ApplyOhMotionKey(VideoMotionKeyframe key, double sizePct, double hTrans, double vTrans, double rotDeg, float width, float height)
        {
            float ratio = (float)(Math.Max(0.01, sizePct) / 100.0);
            key.ScaleBy(new VideoMotionVertex(ratio, ratio));
            float mx = (float)(Math.Abs(1.0 - ratio) * width / 2.0 * hTrans / 100.0);
            float my = (float)(Math.Abs(1.0 - ratio) * height / 2.0 * vTrans / 100.0);
            if (Math.Abs(mx) > 1e-6 || Math.Abs(my) > 1e-6)
                key.MoveBy(new VideoMotionVertex(mx, my));
            if (Math.Abs(rotDeg) > 1e-9)
                key.RotateBy(-rotDeg * Math.PI / 180.0);
        }

        static VideoKeyframeType OhKeyframeType(int index)
        {
            switch (index)
            {
                case 1: return VideoKeyframeType.Fast;
                case 2: return VideoKeyframeType.Slow;
                case 3: return VideoKeyframeType.Smooth;
                case 4: return VideoKeyframeType.Sharp;
                case 5: return VideoKeyframeType.Hold;
                default: return VideoKeyframeType.Linear;
            }
        }

        static CurveType OhCurveType(int index)
        {
            switch (index)
            {
                case 1: return CurveType.Fast;
                case 2: return CurveType.Slow;
                case 3: return CurveType.Smooth;
                case 4: return CurveType.Sharp;
                case 5: return CurveType.None;
                default: return CurveType.Linear;
            }
        }

        static OFXInterpolationType OhOfxType(int index)
        {
            switch (index)
            {
                case 1: return OFXInterpolationType.Fast;
                case 2: return OFXInterpolationType.Slow;
                case 3: return OFXInterpolationType.Smooth;
                case 4: return OFXInterpolationType.Sharp;
                case 5: return OFXInterpolationType.Hold;
                default: return OFXInterpolationType.Linear;
            }
        }

        public static OFXInterpolationType OhOfxTypePublic(int index) { return OhOfxType(index); }

        static void Transform(VideoMotionKeyframe k, bool flipH, bool flipV, double zoomPct, double degrees, double movePctX, double movePctY)
        {
            if (flipH || flipV) k.ScaleBy(new VideoMotionVertex(flipH ? -1f : 1f, flipV ? -1f : 1f));
            double zoom = Math.Max(0.01, zoomPct / 100.0);
            if (Math.Abs(zoom - 1) > 1e-6)
            {
                float s = (float)(1 / zoom);
                k.ScaleBy(new VideoMotionVertex(s, s));
            }
            double ux = k.TopRight.X - k.TopLeft.X, uy = k.TopRight.Y - k.TopLeft.Y;     // box width axis
            double vx = k.BottomLeft.X - k.TopLeft.X, vy = k.BottomLeft.Y - k.TopLeft.Y; // box height axis
            if (movePctX != 0 || movePctY != 0)
            {
                double mx = movePctX / 100.0, my = movePctY / 100.0;
                k.MoveBy(new VideoMotionVertex((float)(-mx * ux + my * vx), (float)(-mx * uy + my * vy)));
            }
            if (degrees != 0)
            {
                double mirrored = (ux * vy - uy * vx) < 0 ? -1 : 1;     // a mirrored box turns the other way
                k.RotateBy(-degrees * Math.PI / 180.0 * mirrored);       // RotateBy(+) turns the picture counter-clockwise
            }
        }

        static VideoKeyframeType KeyType(int curve)
        {
            switch (curve)
            {
                case 1: return VideoKeyframeType.Fast;
                case 2: return VideoKeyframeType.Slow;
                case 3: return VideoKeyframeType.Smooth;
                default: return VideoKeyframeType.Linear;
            }
        }
    }

    /// <summary>Color / light effects through VEGAS's built-in OFX plug-ins.</summary>
    internal static class Looks
    {
        public static void Apply(VideoEvent ev, double len, Job job, int index, Plugins p)
        {
            EffectSpec neg = job.Get(Fx.Negative);
            if (neg != null && neg.Hits(index)) ev.Effects.AddEffect(p.Invert);
            EffectSpec bw = job.Get(Fx.Greyscale);
            if (bw != null && bw.Hits(index)) ev.Effects.AddEffect(p.BlackWhite);

            EffectSpec hue = job.Get(Fx.Hue), sat = job.Get(Fx.Saturation);
            bool satUsed = sat != null && !(sat.A == 100 && sat.B == 100);
            if (hue != null || satUsed)
            {
                Effect hsl = ev.Effects.AddEffect(p.Hsl);
                if (hue != null) Animate(Param(hsl, "AddToHue"), Generator.Clamp(hue.A, 0, 360) / 360, Generator.Clamp(hue.B, 0, 360) / 360, len, hue.Curve);
                if (satUsed) Animate(Param(hsl, "Saturation"), sat.A / 100, sat.B / 100, len, sat.Curve);
            }
            EffectSpec steps = job.Get(Fx.HueSteps);
            if (steps != null)
            {
                int n = (int)Math.Max(2, Math.Round(steps.A));
                if (index % n != 0) Param(ev.Effects.AddEffect(p.Hsl), "AddToHue").Value = (index % n) / (double)n;
            }

            EffectSpec con = job.Get(Fx.Contrast), flash = job.Get(Fx.Flash);
            if (con != null || (flash != null && flash.A > 0))
            {
                Effect bc = ev.Effects.AddEffect(p.BrightContrast);
                if (con != null) Animate(Param(bc, "Contrast"), con.A / 100, con.B / 100, len, con.Curve);
                if (flash != null && flash.A > 0)
                {
                    OFXDoubleParameter bright = Param(bc, "Brightness");
                    bright.IsAnimated = true;
                    bright.SetValueAtTime(Timecode.FromMilliseconds(0), Generator.Clamp(flash.A, 0, 100) / 100);
                    bright.SetValueAtTime(Timecode.FromMilliseconds(len * Generator.Clamp(flash.B, 1, 100) / 100), 0);
                    bright.Keyframes[0].Interpolation = OFXInterpolationType.Fast;
                }
            }

            EffectSpec blur = job.Get(Fx.Blur);
            if (blur != null)
            {
                Effect gb = ev.Effects.AddEffect(p.Blur);
                Animate(Param(gb, "HorizontalRange"), blur.A / 100, blur.B / 100, len, blur.Curve);
                Animate(Param(gb, "VerticalRange"), blur.A / 100, blur.B / 100, len, blur.Curve);
            }

            // Glow: brightness (and contrast if bright>0) animated over glow% of the clip
            EffectSpec semi = job.Get(Fx.SemiPanCrop);
            if (semi != null && Math.Abs(semi.C) > 1e-9 && p.BrightContrast != null)
            {
                try
                {
                    double glowPct = semi.C; // can be negative (reverse), like OH
                    double bright = Generator.Clamp(semi.D, 0, 200) / 100.0;
                    Effect bc = ev.Effects.AddEffect(p.BrightContrast);
                    OFXDoubleParameter brightnessParam = Param(bc, "Brightness");
                    OFXDoubleParameter contrastParam = Param(bc, "Contrast");
                    OFXInterpolationType curve = Motion.OhOfxTypePublic(semi.Curve);
                    ApplyOhGlow(brightnessParam, glowPct, bright, len, curve);
                    if (semi.D > 0)
                        ApplyOhGlow(contrastParam, glowPct, bright, len, curve);
                }
                catch { }
            }
        }

        static void ApplyOhGlow(OFXDoubleParameter param, double glowPct, double bright, double len, OFXInterpolationType curve)
        {
            if (param == null || len <= 0) return;
            param.IsAnimated = true;
            if (glowPct > 0)
            {
                double dur = glowPct / 100.0 * len;
                param.SetValueAtTime(Timecode.FromMilliseconds(0), bright);
                param.SetValueAtTime(Timecode.FromMilliseconds(Math.Max(1, dur)), 0);
                try { param.Keyframes[0].Interpolation = curve; } catch { }
            }
            else
            {
                double dur = (1.0 + glowPct / 100.0) * len;
                if (dur < 0) dur = 0;
                if (dur > len) dur = len;
                param.SetValueAtTime(Timecode.FromMilliseconds(0), 0);
                param.SetValueAtTime(Timecode.FromMilliseconds(Math.Max(1, dur)), 0);
                param.SetValueAtTime(Timecode.FromMilliseconds(len), bright);
                try { if (param.Keyframes.Count > 1) param.Keyframes[param.Keyframes.Count - 2].Interpolation = curve; } catch { }
            }
        }

        static OFXDoubleParameter Param(Effect fx, string name)
        {
            OFXDoubleParameter p = fx.OFXEffect.FindParameterByName(name) as OFXDoubleParameter;
            if (p == null) throw new UserError("A VEGAS effect is missing its \"" + name + "\" setting, so the run was stopped.");
            return p;
        }

        static void Animate(OFXDoubleParameter p, double a, double b, double len, int curve)
        {
            if (Math.Abs(a - b) < 1e-9) { p.Value = a; return; }
            p.IsAnimated = true;
            p.SetValueAtTime(Timecode.FromMilliseconds(0), a);
            p.SetValueAtTime(Timecode.FromMilliseconds(len), b);
            p.Keyframes[0].Interpolation = Curve(curve);
        }

        static OFXInterpolationType Curve(int curve)
        {
            switch (curve)
            {
                case 1: return OFXInterpolationType.Fast;
                case 2: return OFXInterpolationType.Slow;
                case 3: return OFXInterpolationType.Smooth;
                default: return OFXInterpolationType.Linear;
            }
        }
    }

    // =========================================================================================
    //  Main window
    // =========================================================================================

    internal sealed class MainForm : Form
    {
        // Layout in 96-dpi pixels (scaled by Theme.D).
        const int M = 16, HEAD = 58, FOOT = 58, GAP = 10, LEFT = 260, PAD = 16, KEY = 118, ROW = 28, PITCH = 38, TOP = 34;
        public static readonly string[] TabNames = { "Placement", "Timing", "Notes", "Effects" };

        static readonly string[] LongHints = {
            "Extend: the clip keeps playing past its end.",
            "Freeze: the clip holds its last frame.",
            "Stretch: the clip slows down to fill the note." };

        readonly SourceClip source;       // selected on the timeline; may be null when subclips cover everything
        readonly Subclips subclips;
        readonly Settings settings;
        readonly double cursorMs;
        readonly VideoTrack targetTrack;
        readonly string targetName;
        FlpProject flp;
        Song song;
        double bpmShown;
        bool[] picked = new bool[0];
        readonly Dictionary<Part, SourceClip> matched = new Dictionary<Part, SourceClip>();
        readonly List<EffectSpec> effects = new List<EffectSpec>();
        readonly List<EffectRow> rows = new List<EffectRow>();
        readonly ToolTip tips;

        Label titleLbl, fileLbl, bpmUnit, clipKey, clipVal, startKey, destKey, audioKey, lenKey, toLbl,
            stepKey, slideKey, easeKey, easeUnit, pitchKey, rootKey, longKey, opKey, mutedKey, mutedHint,
            poseKey, poseHint, notesEmpty, fxEmpty, summaryLbl;
        NumBox bpmBox, easeBox;
        TimeField customBox;
        Btn changeBtn, allBtn, noneBtn, addFxBtn, savePresetBtn, delPresetBtn, cancelBtn, goBtn;
        Card chCard, tabCard;
        TabStrip tabs;
        Panel[] pages;
        ChannelList chList;
        Segmented startSeg, destSeg, longSeg, slideSeg, pitchSeg, mutedSeg;
        Dropdown arrDd, minDd, maxDd, stepDd, rootDd, presetDd, languageDd, themeDd;
        Toggle opToggle, audioToggle, chordToggle;
        Label chordKey;
        Btn trackMotionBtn;
        TrackMotionSpec trackMotionSpec = new TrackMotionSpec();
        PosePanel slidePose;
        Panel fxPanel;

        static int D(double v) { return Theme.D(v); }

        public MainForm(Vegas vegas, SourceClip source, Subclips subclips, FlpProject flp, Settings st, bool restoreChecks)
            : this(vegas.Transport.CursorPosition.ToMilliseconds(), SelectedTrack(vegas, source), source, subclips, flp, st, restoreChecks) { }

        static VideoTrack SelectedTrack(Vegas vegas, SourceClip source)
        {
            foreach (Track t in vegas.Project.Tracks)
                if (t.Selected && t.IsVideo()) return t as VideoTrack;
            return source != null ? source.Track as VideoTrack : null;
        }

        internal MainForm(double cursorMs, VideoTrack targetTrack, SourceClip source, Subclips subclips, FlpProject flp, Settings st, bool restoreChecks)
        {
            this.source = source;
            this.subclips = subclips;
            this.settings = st;
            this.cursorMs = cursorMs;
            this.targetTrack = targetTrack;
            if (targetTrack != null)
                targetName = string.IsNullOrEmpty(targetTrack.Name) ? "Track " + (targetTrack.Index + 1) : targetTrack.Name;

            Text = "Sunviz";
            AutoScaleMode = AutoScaleMode.None;
            Font = Theme.Base;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ShowIcon = true;
            try
            {
                string iconPath = Path.Combine(Path.GetDirectoryName(Script.File), "Sunviz.ico");
                if (File.Exists(iconPath)) Icon = new Icon(iconPath);
            }
            catch { }
            StartPosition = FormStartPosition.CenterParent;
            DoubleBuffered = true;
            KeyPreview = true;
            tips = Theme.MakeToolTip();

            Build();
            ApplyLanguage();
            foreach (EffectSpec e in st.Effects) effects.Add(e.Clone());
            RebuildRows();
            RefreshPresets(st.Preset);
            SetProject(flp, restoreChecks ? st.Checked : null, restoreChecks ? st.Arrangement : null);
            tabs.Value = st.Tab;
            ShowPage();

            Size min = new Size(D(820), D(560));
            Size want = st.WinW > 0 ? new Size(Math.Max(min.Width, D(st.WinW)), Math.Max(min.Height, D(st.WinH))) : new Size(D(920), D(640));
            Rectangle work = Screen.FromPoint(Cursor.Position).WorkingArea;
            want = new Size(Math.Min(want.Width, work.Width - D(20)), Math.Min(want.Height, work.Height - D(50)));
            MinimumSize = SizeFromClientSize(new Size(Math.Min(min.Width, want.Width), Math.Min(min.Height, want.Height)));
            ClientSize = want;
            DoLayout();
        }

        void ApplyLanguage()
        {
            Dictionary<string, string[]> words = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                { "Sunviz", new string[] { "Sunviz", "Sunviz", "Sunviz" } },
                { "Change FLP…", new string[] { "Change FLP…", "Изменить проект…", "Cambiar proyecto…" } },
                { "Arrangement", new string[] { "Arrangement", "Аранжировка", "Arreglo" } },
                { "Choose language", new string[] { "Choose language", "Язык", "Idioma" } },
                { "Theme", new string[] { "Theme", "Тема", "Tema" } },
                { "Light", new string[] { "Light", "Светлая", "Claro" } },
                { "Dark", new string[] { "Dark", "Тёмная", "Oscuro" } },
                { "Sunset", new string[] { "Sunset", "Закат", "Atardecer" } },
                { "Sunrise", new string[] { "Sunrise", "Рассвет", "Amanecer" } },
                { "Start", new string[] { "Start", "Начало", "Inicio" } },
                { "Extend", new string[] { "Extend", "Продлить", "Extender" } },
                { "Freeze", new string[] { "Freeze", "Заморозить", "Congelar" } },
                { "Stretch", new string[] { "Stretch", "Растянуть", "Estirar" } },
                { "Only audio clips in this arrangement — no notes to slide or pitch.", new string[] { "Only audio clips in this arrangement — no notes to slide or pitch.", "В этой аранжировке только аудиоклипы — нет нот для скольжения или изменения высоты.", "Solo hay clips de audio en este arreglo; no hay notas para deslizar o cambiar el tono." } },
                { "No saved presets yet", new string[] { "No saved presets yet", "Сохранённых пресетов пока нет", "Aún no hay ajustes guardados" } },
                { "Add effect", new string[] { "Add effect", "Добавить эффект", "Añadir efecto" } },
                { "Open", new string[] { "Open", "Открыть", "Abrir" } },
                { "Select FLP", new string[] { "Select FLP", "Выбрать FLP", "Seleccionar FLP" } },
                { "None selected on the timeline", new string[] { "None selected on the timeline", "На таймлайне ничего не выбрано", "No hay nada seleccionado en la línea de tiempo" } },
                { "channel", new string[] { "channel", "канал", "canal" } },
                { "no clip", new string[] { "no clip", "нет клипа", "sin clip" } },
                { "subclip", new string[] { "subclip", "субклип", "subclip" } },
                { "subclips", new string[] { "subclips", "субклипов", "subclips" } },
                { "tempo automation", new string[] { "tempo automation", "автоматизация темпа", "automatización de tempo" } },
                { "Something went wrong:", new string[] { "Something went wrong:", "Произошла ошибка:", "Algo salió mal:" } },
                { "Select the clip to place first.", new string[] { "Select the clip to place first.", "Сначала выберите клип для размещения.", "Primero selecciona el clip que se colocará." } },
                { "Tick at least one channel.", new string[] { "Tick at least one channel.", "Выберите хотя бы один канал.", "Marca al menos un canal." } },
                { "Pan/Crop keyframes", new string[] { "Pan/Crop keyframes", "Ключевые кадры панорамирования/кадрирования", "Fotogramas clave de panorámica/recorte" } },
                { "Reset", new string[] { "Reset", "Сбросить", "Restablecer" } },
                { "Zoom", new string[] { "Zoom", "Масштаб", "Zoom" } },
                { "Angle", new string[] { "Angle", "Угол", "Ángulo" } },
                { "Nothing here", new string[] { "Nothing here", "Здесь ничего нет", "No hay nada aquí" } },
                { "Change FLP", new string[] { "Change FLP", "Изменить FLP", "Cambiar FLP" } },
                { "Channels", new string[] { "Channels", "Каналы", "Canales" } },
                { "All", new string[] { "All", "Все", "Todos" } },
                { "None", new string[] { "None", "Ничего", "Ninguno" } },
                { "Clip", new string[] { "Clip", "Клип", "Clip" } },
                { "Start at", new string[] { "Start at", "Начать с", "Empezar en" } },
                { "Put on", new string[] { "Put on", "Разместить на", "Colocar en" } },
                { "New tracks", new string[] { "New tracks", "Новые дорожки", "Pistas nuevas" } },
                { "Selected track", new string[] { "Selected track", "Выбранная дорожка", "Pista seleccionada" } },
                { "Audio", new string[] { "Audio", "Аудио", "Audio" } },
                { "Length", new string[] { "Length", "Длительность", "Duración" } },
                { "Effects", new string[] { "Effects", "Эффекты", "Efectos" } },
                { "Notes", new string[] { "Notes", "Ноты", "Notas" } },
                { "Placement", new string[] { "Placement", "Размещение", "Colocación" } },
                { "Timing", new string[] { "Timing", "Время", "Tiempo" } },
                { "Save", new string[] { "Save", "Сохранить", "Guardar" } },
                { "Delete", new string[] { "Delete", "Удалить", "Eliminar" } },
                { "Cancel", new string[] { "Cancel", "Отмена", "Cancelar" } },
                { "Generate", new string[] { "Generate", "Создать", "Generar" } },
                { "Presets", new string[] { "Presets", "Пресеты", "Preajustes" } },
                { "Preset name", new string[] { "Preset name", "Имя пресета", "Nombre del preajuste" } },
                { "BPM", new string[] { "BPM", "BPM", "BPM" } },
                { "Project start", new string[] { "Project start", "Начало проекта", "Inicio del proyecto" } },
                { "Cursor", new string[] { "Cursor", "Курсор", "Cursor" } },
                { "Custom", new string[] { "Custom", "Своё", "Personalizado" } },
                { "Step length", new string[] { "Step length", "Длина шага", "Duración del paso" } },
                { "Slide", new string[] { "Slide", "Скольжение", "Deslizamiento" } },
                { "Pitch", new string[] { "Pitch", "Высота тона", "Tono" } },
                { "Root", new string[] { "Root", "Основная нота", "Nota raíz" } },
                { "Muted", new string[] { "Muted", "Отключённые", "Silenciados" } },
                { "Save preset", new string[] { "Save preset", "Сохранить пресет", "Guardar preajuste" } },
                { "Delete preset", new string[] { "Delete preset", "Удалить пресет", "Eliminar preajuste" } },
                { "Step hits", new string[] { "Step hits", "Шаговые хиты", "Golpes de paso" } },
                { "Long notes", new string[] { "Long notes", "Длинные ноты", "Notas largas" } },
                { "Slides", new string[] { "Slides", "Скольжения", "Deslizamientos" } },
                { "Slide pose", new string[] { "Slide pose", "Поза слайда", "Pose de deslizamiento" } },
                { "to", new string[] { "to", "до", "a" } },
                { "Skip", new string[] { "Skip", "Пропуск", "Omitir" } },
                { "Include", new string[] { "Include", "Включить", "Incluir" } },
                { "Continue", new string[] { "Continue", "Продолжить", "Continuar" } },
                { "Pop", new string[] { "Pop", "Поп", "Pop" } },
                { "Toggle", new string[] { "Toggle", "Перекл.", "Alternar" } },
                { "New clip", new string[] { "New clip", "Новый клип", "Nuevo clip" } },
                { "Off", new string[] { "Off", "Выкл", "Apagado" } },
                { "Shift", new string[] { "Shift", "Сдвиг", "Desplazar" } },
                { "Resample", new string[] { "Resample", "Ресэмпл", "Remuestrear" } },
                { "Pick Pop or Toggle to set where a slide sends the picture.", new string[] { "Pick Pop or Toggle to set where a slide sends the picture.", "Выберите Поп или Перекл., чтобы задать, куда слайд отправит картинку.", "Elige Pop o Alternar para indicar adónde envía el deslizamiento la imagen." } },
                { "No effects — clips are placed as they are.", new string[] { "No effects — clips are placed as they are.", "Нет эффектов — клипы размещаются как есть.", "Sin efectos: los clips se colocan tal cual." } },
                { "+  Add effect", new string[] { "+  Add effect", "+  Добавить эффект", "+  Añadir efecto" } },
                { "Velocity sync", new string[] { "Velocity sync", "Синхр. Velocity", "Sinc. Velocity" } },
                { "Chord multitrack", new string[] { "Chord multitrack", "Создание аккордов", "Multitrack acordes" } },
                { "Semi-Manual Pan/Crop", new string[] { "Semi-Manual Pan/Crop", "Полуручной Pan/Crop", "Pan/Crop semi-manual" } },
                { "Motion params…", new string[] { "Motion params…", "Параметры движения…", "Parámetros de movimiento…" } },
                { "Opacity", new string[] { "Opacity", "Прозрачность", "Opacidad" } },
                { "Until next hit", new string[] { "Until next hit", "До след. хита", "Hasta el sig." } },
                { "Sample length", new string[] { "Sample length", "Длина сэмпла", "Long. muestra" } },
                { "1/1 (bar)", new string[] { "1/1 (bar)", "1/1 (такт)", "1/1 (compás)" } },
                { "already added", new string[] { "already added", "уже добавлено", "ya añadido" } },
                { "MOTION", new string[] { "MOTION", "ДВИЖЕНИЕ", "MOVIMIENTO" } },
                { "COLOR", new string[] { "COLOR", "ЦВЕТ", "COLOR" } },
                { "LIGHT & TIME", new string[] { "LIGHT & TIME", "СВЕТ И ВРЕМЯ", "LUZ Y TIEMPO" } },
                { "Pan/Crop", new string[] { "Pan/Crop", "Pan/Crop", "Pan/Crop" } },
                { "Rotate", new string[] { "Rotate", "Поворот", "Rotar" } },
                { "Move", new string[] { "Move", "Сдвиг", "Mover" } },
                { "Flip", new string[] { "Flip", "Отражение", "Voltear" } },
                { "Hue shift", new string[] { "Hue shift", "Оттенок", "Tono" } },
                { "Hue steps", new string[] { "Hue steps", "Шаги оттенка", "Pasos de tono" } },
                { "Saturation", new string[] { "Saturation", "Насыщенность", "Saturación" } },
                { "Contrast", new string[] { "Contrast", "Контраст", "Contraste" } },
                { "Negative", new string[] { "Negative", "Негатив", "Negativo" } },
                { "Greyscale", new string[] { "Greyscale", "Ч/б", "Escala grises" } },
                { "Flash", new string[] { "Flash", "Вспышка", "Flash" } },
                { "Fade", new string[] { "Fade", "Затухание", "Fundido" } },
                { "Blur", new string[] { "Blur", "Размытие", "Desenfoque" } },
                { "Reverse", new string[] { "Reverse", "Реверс", "Reversa" } },
                { "Ease", new string[] { "Ease", "Плавн.", "Suav." } },
                { "ms", new string[] { "ms", "мс", "ms" } },
                { "Track Motion…", new string[] { "Track Motion…", "Track Motion…", "Track Motion…" } },
                { "Edit keyframes…", new string[] { "Edit keyframes…", "Кадры…", "Editar fotogramas…" } },
                { "Horizontal", new string[] { "Horizontal", "Горизонт.", "Horizontal" } },
                { "Vertical", new string[] { "Vertical", "Вертикаль", "Vertical" } },
                { "Both", new string[] { "Both", "Оба", "Ambos" } },
                { "Ease out", new string[] { "Ease out", "Плавн. исход", "Ease out" } },
                { "Ease in", new string[] { "Ease in", "Плавн. вход", "Ease in" } },
                { "Linear", new string[] { "Linear", "Линейно", "Lineal" } },

            };
            int lang = languageDd == null ? 0 : languageDd.Value;
            if (lang < 0 || lang > 2) lang = 0;
            Ui.LangIndex = lang;
            ApplyLanguageTo(this, words, lang);
            if (themeDd != null && themeDd.Items.Count == 4)
            {
                int selectedTheme = themeDd.Value;
                string[][] captions = {
                    new string[] { "Light", "Светлая", "Claro" },
                    new string[] { "Dark", "Тёмная", "Oscuro" },
                    new string[] { "Sunset", "Закат", "Atardecer" },
                    new string[] { "Sunrise", "Рассвет", "Amanecer" }
                };
                for (int i = 0; i < 4; i++) themeDd.Items[i] = captions[i][lang];
                themeDd.SetValueSilently(selectedTheme < 0 ? 0 : selectedTheme);
                themeDd.Invalidate();
            }
            // Keep language names fixed (they are the language identifiers themselves)
            if (languageDd != null && languageDd.Items.Count == 3)
            {
                languageDd.Items[0] = "English";
                languageDd.Items[1] = "Русский";
                languageDd.Items[2] = "Español";
                languageDd.Invalidate();
            }

            // Translate tabs
            if (tabs != null)
            {
                string[][] tabCaps = {
                    new string[] { "Placement", "Размещение", "Colocación" },
                    new string[] { "Timing", "Время", "Tiempo" },
                    new string[] { "Notes", "Ноты", "Notas" },
                    new string[] { "Effects", "Эффекты", "Efectos" }
                };
                tabs.SetItems(tabCaps[0][lang], tabCaps[1][lang], tabCaps[2][lang], tabCaps[3][lang]);
            }

            // Translate segmented controls
            if (startSeg != null)
            {
                string[][] caps = {
                    new string[] { "Project start", "Начало проекта", "Inicio del proyecto" },
                    new string[] { "Cursor", "Курсор", "Cursor" },
                    new string[] { "Custom", "Своё", "Personalizado" }
                };
                startSeg.SetItems(caps[0][lang], caps[1][lang], caps[2][lang]);
            }
            if (destSeg != null)
            {
                string[][] caps = {
                    new string[] { "New tracks", "Новые дорожки", "Pistas nuevas" },
                    new string[] { "Selected track", "Выбранная дорожка", "Pista seleccionada" }
                };
                destSeg.SetItems(caps[0][lang], caps[1][lang]);
            }
            if (longSeg != null)
            {
                string[][] caps = {
                    new string[] { "Extend", "Продлить", "Extender" },
                    new string[] { "Freeze", "Заморозить", "Congelar" },
                    new string[] { "Stretch", "Растянуть", "Estirar" }
                };
                longSeg.SetItems(caps[0][lang], caps[1][lang], caps[2][lang]);
            }
            if (slideSeg != null)
            {
                string[][] caps = {
                    new string[] { "Continue", "Продолжить", "Continuar" },
                    new string[] { "Pop", "Поп", "Pop" },
                    new string[] { "Toggle", "Перекл.", "Alternar" },
                    new string[] { "New clip", "Новый клип", "Nuevo clip" }
                };
                slideSeg.SetItems(caps[0][lang], caps[1][lang], caps[2][lang], caps[3][lang]);
            }
            if (pitchSeg != null)
            {
                string[][] caps = {
                    new string[] { "Off", "Выкл", "Apagado" },
                    new string[] { "Shift", "Сдвиг", "Desplazar" },
                    new string[] { "Resample", "Ресэмпл", "Remuestrear" }
                };
                pitchSeg.SetItems(caps[0][lang], caps[1][lang], caps[2][lang]);
            }
            if (mutedSeg != null)
            {
                string[][] caps = {
                    new string[] { "Skip", "Пропуск", "Omitir" },
                    new string[] { "Include", "Включить", "Incluir" }
                };
                try { mutedSeg.SetItems(caps[0][lang], caps[1][lang]); } catch { }
            }

            // Translate length / step dropdown lists (index meanings stay the same)
            if (minDd != null && maxDd != null)
            {
                string[][] len = {
                    new string[] { "Off", "Выкл", "Apagado" },
                    new string[] { "1/64", "1/64", "1/64" },
                    new string[] { "1/32", "1/32", "1/32" },
                    new string[] { "1/16", "1/16", "1/16" },
                    new string[] { "1/8", "1/8", "1/8" },
                    new string[] { "1/4", "1/4", "1/4" },
                    new string[] { "1/2", "1/2", "1/2" },
                    new string[] { "1/1 (bar)", "1/1 (такт)", "1/1 (compás)" }
                };
                int vmin = minDd.Value, vmax = maxDd.Value;
                minDd.Items.Clear();
                maxDd.Items.Clear();
                for (int i = 0; i < len.Length; i++)
                {
                    minDd.Items.Add(len[i][lang]);
                    maxDd.Items.Add(len[i][lang]);
                }
                minDd.SetValueSilently(vmin);
                maxDd.SetValueSilently(vmax);
                minDd.Invalidate();
                maxDd.Invalidate();
            }
            if (stepDd != null)
            {
                string[][] steps = {
                    new string[] { "Until next hit", "До след. хита", "Hasta el sig." },
                    new string[] { "Sample length", "Длина сэмпла", "Long. muestra" },
                    new string[] { "1/64", "1/64", "1/64" },
                    new string[] { "1/32", "1/32", "1/32" },
                    new string[] { "1/16", "1/16", "1/16" },
                    new string[] { "1/8", "1/8", "1/8" },
                    new string[] { "1/4", "1/4", "1/4" },
                    new string[] { "1/2", "1/2", "1/2" },
                    new string[] { "1/1 (bar)", "1/1 (такт)", "1/1 (compás)" }
                };
                int vs = stepDd.Value;
                stepDd.Items.Clear();
                for (int i = 0; i < steps.Length; i++) stepDd.Items.Add(steps[i][lang]);
                stepDd.SetValueSilently(vs);
                stepDd.Invalidate();
            }

            // Relayout so buttons/segments grow to fit translated text
            try { UpdateTrackMotionButton(); } catch { }
            try { DoLayout(); } catch { }
            try { SyncHints(); } catch { }
            try
            {
                foreach (EffectRow row in rows)
                    row.RefreshLanguage();
            }
            catch { }
        }

        static void ApplyLanguageTo(Control parent, Dictionary<string, string[]> words, int lang)
        {
            foreach (Control c in parent.Controls)
            {
                // Skip custom dropdowns and text entry fields; they are updated explicitly where needed
                if (!(c is ComboBox) && !(c is Dropdown) && !(c is NumBox) && !(c is TimeField))
                {
                    foreach (KeyValuePair<string, string[]> pair in words)
                    {
                        bool match = false;
                        for (int i = 0; i < pair.Value.Length; i++)
                            if (string.Equals(c.Text, pair.Value[i], StringComparison.OrdinalIgnoreCase)) { match = true; break; }
                        if (match) { c.Text = pair.Value[lang]; break; }
                    }
                }
                ApplyLanguageTo(c, words, lang);
            }
        }

        // ---------------------------------------------------------------- building

        Label Lbl(Control parent, string text, Color color)
        {
            Label l = new Label();
            l.AutoSize = false;
            l.UseMnemonic = false;
            l.AutoEllipsis = false;
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.ForeColor = color;
            l.Text = text;
            parent.Controls.Add(l);
            return l;
        }

        Panel Page()
        {
            Panel p = new Panel();
            p.BackColor = Theme.Card;
            tabCard.Controls.Add(p);
            return p;
        }

        void Build()
        {
            // header
            titleLbl = Lbl(this, "Sunviz", Theme.Text);
            titleLbl.Font = Theme.Title;
            fileLbl = Lbl(this, "", Theme.Dim);
            arrDd = new Dropdown(new string[0]);
            arrDd.Changed += delegate { if (flp != null && arrDd.Value >= 0) SetSong(flp.Arrangements[arrDd.Value], null); };
            Controls.Add(arrDd);
            tips.SetToolTip(arrDd, "Which playlist arrangement to place.");
            bpmBox = new NumBox(120, 1, 3000, 1, 3);
            bpmBox.ValueChanged += delegate { UpdateSummary(); };
            Controls.Add(bpmBox);
            tips.SetToolTip(bpmBox, "Starting tempo of the project. Change it to re-time everything (tempo automation scales along).");
            bpmUnit = Lbl(this, "BPM", Theme.Faint);
            changeBtn = new Btn("Change FLP…", BtnKind.Secondary);
            changeBtn.Click += delegate { ChangeFlp(); };
            Controls.Add(changeBtn);

            languageDd = new Dropdown(new string[] { "English", "Русский", "Español" });
            languageDd.Value = settings.Language == "Русский" ? 1 : settings.Language == "Español" ? 2 : 0;
            Ui.LangIndex = languageDd.Value;
            languageDd.Changed += delegate
            {
                settings.Language = languageDd.Items[Math.Max(0, languageDd.Value)];
                ApplyLanguage();
            };
            Controls.Add(languageDd);
            tips.SetToolTip(languageDd, "Language / Язык / Idioma");

            themeDd = new Dropdown(new string[] { "Light", "Dark", "Sunset", "Sunrise" });
            string[] themeKeys = { "Light", "Dark", "Sunset", "Sunrise" };
            int themeIndex = Array.IndexOf(themeKeys, settings.ThemeName);
            themeDd.Value = themeIndex < 0 ? 0 : themeIndex;
            themeDd.Changed += delegate
            {
                settings.ThemeName = themeKeys[Math.Max(0, themeDd.Value)];
                Theme.Set(settings.ThemeName);
                Theme.Recolor(this);
                DoLayout();
            };
            Controls.Add(themeDd);
            tips.SetToolTip(themeDd, "Theme / Тема / Tema");

            // channels (always visible: every tab applies to the ticked channels)
            chCard = AddCard("Channels");
            allBtn = SmallBtn(chCard, "All");
            allBtn.Click += delegate { SetAllPicked(true); };
            noneBtn = SmallBtn(chCard, "None");
            noneBtn.Click += delegate { SetAllPicked(false); };
            chList = new ChannelList();
            chList.SourceTag = delegate (Part p) { return matched.ContainsKey(p) ? "subclip" : source == null ? "no clip" : ""; };
            chList.PickedChanged += delegate { UpdateSummary(); };
            chCard.Controls.Add(chList);

            // tabs
            tabCard = AddCard("");
            tabs = new TabStrip(TabNames);
            tabs.Changed += delegate { ShowPage(); };
            tabCard.Controls.Add(tabs);
            pages = new Panel[] { Page(), Page(), Page(), Page() };
            Panel place = pages[0], time = pages[1], notes = pages[2], fx = pages[3];

            // -- placement
            clipKey = Lbl(place, "Clip", Theme.Dim);
            clipVal = Lbl(place, "", Theme.Text);
            startKey = Lbl(place, "Start at", Theme.Dim);
            startSeg = new Segmented("Project start", "Cursor", "Custom");
            startSeg.Value = settings.StartMode;
            startSeg.Changed += delegate
            {
                if (startSeg.Value == 2 && customBox.Milliseconds <= 0 && cursorMs > 0) customBox.Milliseconds = cursorMs;
                SyncHints();
            };
            place.Controls.Add(startSeg);
            customBox = new TimeField();
            double custom = TimeField.Parse(settings.CustomStart);
            customBox.Milliseconds = double.IsNaN(custom) ? 0 : custom;
            tips.SetToolTip(customBox, "Where the song's 0:00 lands, e.g. 1:23.456 or 83.456 (seconds).");
            place.Controls.Add(customBox);
            destKey = Lbl(place, "Put on", Theme.Dim);
            destSeg = new Segmented("New tracks", "Selected track");
            destSeg.Value = settings.Destination;
            destSeg.Changed += delegate { SyncHints(); UpdateSummary(); };
            place.Controls.Add(destSeg);
            audioKey = Lbl(place, "Audio", Theme.Dim);
            audioToggle = new Toggle();
            audioToggle.Checked = settings.Audio;
            audioToggle.Changed += delegate { SyncHints(); UpdateSummary(); };
            place.Controls.Add(audioToggle);
            chordKey = Lbl(place, "Chord multitrack", Theme.Dim);
            chordToggle = new Toggle();
            chordToggle.Checked = settings.ChordMultitrack;
            chordToggle.Changed += delegate { SyncHints(); UpdateSummary(); };
            place.Controls.Add(chordToggle);
            tips.SetToolTip(chordToggle, "On: each note in a chord gets its own video track. Off: a chord becomes one clip.");
            opKey = Lbl(place, "Velocity sync", Theme.Dim);
            opToggle = new Toggle();
            opToggle.Checked = settings.Velocity;
            opToggle.Changed += delegate { SyncHints(); };
            place.Controls.Add(opToggle);
            tips.SetToolTip(opToggle, "On: track opacity follows note velocity from the FLP pattern. Off: opacity stays at 100%.");
            trackMotionSpec = settings.TrackMotion != null ? settings.TrackMotion.Clone() : new TrackMotionSpec();
            try
            {
                int fw = FrameRef.Width > 0 ? FrameRef.Width : 1920;
                int fh = FrameRef.Height > 0 ? FrameRef.Height : 1080;
                if (trackMotionSpec.Width < 2) trackMotionSpec.Width = fw;
                if (trackMotionSpec.Height < 2) trackMotionSpec.Height = fh;
            }
            catch { }
            trackMotionBtn = new Btn("Track Motion…", BtnKind.Secondary);
            trackMotionBtn.Click += delegate { OpenTrackMotion(); };
            place.Controls.Add(trackMotionBtn);
            tips.SetToolTip(trackMotionBtn, "Set Track Motion (position, size, rotation) applied to each generated video track.");

            // -- timing
            lenKey = Lbl(time, "Length", Theme.Dim);
            tips.SetToolTip(lenKey, "Shortest and longest clip, in note values. A clip still ends where the next one starts.");
            minDd = new Dropdown(Planner.LengthNames);
            minDd.Value = settings.MinLen;
            time.Controls.Add(minDd);
            tips.SetToolTip(minDd, "Shortest: notes shorter than this are lengthened.");
            toLbl = Lbl(time, "to", Theme.Faint);
            toLbl.TextAlign = ContentAlignment.MiddleCenter;
            maxDd = new Dropdown(Planner.LengthNames);
            maxDd.Value = settings.MaxLen;
            time.Controls.Add(maxDd);
            tips.SetToolTip(maxDd, "Longest: notes longer than this are cut. Set both the same for fixed-length clips.");
            stepKey = Lbl(time, "Step hits", Theme.Dim);
            tips.SetToolTip(stepKey, "How long a channel-rack step lasts. FL stores steps without a length.");
            stepDd = new Dropdown(Planner.StepNames);
            stepDd.Value = settings.StepLen;
            time.Controls.Add(stepDd);
            longKey = Lbl(time, "Long notes", Theme.Dim);
            longSeg = new Segmented("Extend", "Freeze", "Stretch");
            longSeg.Value = settings.LongMode;
            longSeg.Changed += delegate { SyncHints(); };
            time.Controls.Add(longSeg);
            mutedKey = Lbl(time, "Muted", Theme.Dim);
            tips.SetToolTip(mutedKey, "Clips that are muted in the playlist, or sit on a muted playlist track.");
            mutedSeg = new Segmented("Skip", "Include");
            mutedSeg.Value = settings.IncludeMuted ? 1 : 0;
            mutedSeg.Changed += delegate { SyncHints(); UpdateSummary(); };
            time.Controls.Add(mutedSeg);
            mutedHint = Lbl(time, "", Theme.Faint);

            // -- notes: slides and pitch
            slideKey = Lbl(notes, "Slides", Theme.Dim);
            tips.SetToolTip(slideKey, "FL slide notes glide the note that's already playing instead of starting a new one.");
            slideSeg = new Segmented(Planner.SlideNames);
            slideSeg.Value = settings.SlideMode;
            slideSeg.Changed += delegate { SyncHints(); UpdateSummary(); DoLayout(); };
            notes.Controls.Add(slideSeg);
            easeKey = Lbl(notes, "Ease", Theme.Dim);
            easeKey.TextAlign = ContentAlignment.MiddleRight;
            easeBox = new NumBox(settings.SlideEaseMs, 0, 5000, 10, 0);
            notes.Controls.Add(easeBox);
            easeUnit = Lbl(notes, "ms", Theme.Faint);
            pitchKey = Lbl(notes, "Pitch", Theme.Dim);
            tips.SetToolTip(pitchKey, "Pitch each clip by how far its note is from the root note.");
            pitchSeg = new Segmented(Planner.PitchNames);
            pitchSeg.Value = settings.PitchMode;
            pitchSeg.Changed += delegate { SyncHints(); UpdateSummary(); };
            notes.Controls.Add(pitchSeg);
            rootKey = Lbl(notes, "Root", Theme.Dim);
            rootKey.TextAlign = ContentAlignment.MiddleRight;
            rootDd = new Dropdown(Planner.RootNames());
            rootDd.Value = settings.Root - Planner.RootLow;
            notes.Controls.Add(rootDd);
            tips.SetToolTip(rootDd, "The note that plays the clip as recorded. FL numbering: C5 is middle C (key 60).");
            poseKey = Lbl(notes, "Slide pose", Theme.Dim);
            poseKey.TextAlign = ContentAlignment.TopLeft;
            slidePose = new PosePanel(tips);
            slidePose.Value = settings.SlidePose;
            notes.Controls.Add(slidePose);
            poseHint = Lbl(notes, "Pick Pop or Toggle to set where a slide sends the picture.", Theme.Faint);
            notesEmpty = Lbl(notes, "Only audio clips in this arrangement — no notes to slide or pitch.", Theme.Faint);

            // -- effects
            presetDd = new Dropdown(new string[0]);
            presetDd.Placeholder = "Presets";
            presetDd.EmptyText = "No saved presets yet";
            presetDd.Changed += delegate { LoadPreset(); };
            fx.Controls.Add(presetDd);
            savePresetBtn = new Btn("Save", BtnKind.Secondary);
            savePresetBtn.Click += delegate { SavePreset(); };
            tips.SetToolTip(savePresetBtn, "Save these effects as a preset.");
            fx.Controls.Add(savePresetBtn);
            delPresetBtn = new Btn("Delete", BtnKind.Secondary);
            delPresetBtn.Click += delegate { DeletePreset(); };
            fx.Controls.Add(delPresetBtn);
            fxPanel = new Panel();
            fxPanel.AutoScroll = true;
            fxPanel.BackColor = Theme.Card;
            fxPanel.Resize += delegate { LayoutRows(); };
            fxPanel.HandleCreated += delegate { Native.DarkScrollbars(fxPanel); };
            fx.Controls.Add(fxPanel);
            fxEmpty = Lbl(fxPanel, "No effects — clips are placed as they are.", Theme.Faint);
            fxEmpty.TextAlign = ContentAlignment.MiddleCenter;
            addFxBtn = new Btn("+  Add effect", BtnKind.Secondary);
            addFxBtn.Click += delegate { ShowAddMenu(); };
            fx.Controls.Add(addFxBtn);

            // footer
            summaryLbl = Lbl(this, "", Theme.Dim);
            cancelBtn = new Btn("Cancel", BtnKind.Secondary);
            cancelBtn.DialogResult = DialogResult.Cancel;
            Controls.Add(cancelBtn);
            goBtn = new Btn("Generate", BtnKind.Primary);
            goBtn.Click += delegate { Generate(); };
            Controls.Add(goBtn);
            AcceptButton = goBtn;
            CancelButton = cancelBtn;

            SyncHints();
        }

        Card AddCard(string title)
        {
            Card c = new Card(title);
            Controls.Add(c);
            return c;
        }

        Btn SmallBtn(Control parent, string text)
        {
            Btn b = new Btn(text, BtnKind.Ghost);
            b.Font = Theme.Small;
            parent.Controls.Add(b);
            return b;
        }

        static string Seconds(double ms)
        {
            return (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " s";
        }

        void ShowPage()
        {
            for (int i = 0; i < pages.Length; i++) pages[i].Visible = i == tabs.Value;
        }

        // ---------------------------------------------------------------- layout

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            DoLayout();
            Invalidate();
        }

        /// <summary>One "key  control" row; returns the y of the next row.</summary>
        int RowAt(int y, bool visible, Label key, params Control[] parts)
        {
            key.Visible = visible;
            foreach (Control c in parts) c.Visible = visible;
            if (!visible) return y;
            key.SetBounds(D(PAD), y, D(KEY), D(ROW));
            return y + D(PITCH);
        }

        static int TextWidth(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            return TextRenderer.MeasureText(text, Theme.Base).Width;
        }

        /// <summary>Minimum width so every segment label fits without ellipsis.</summary>
        static int MeasureSegWidth(Segmented seg, int rowH)
        {
            if (seg == null) return D(120);
            int pad = Theme.D(28); // left+right padding per slot
            int total = 0;
            string[] items = seg.GetItems();
            if (items == null || items.Length == 0) return D(120);
            foreach (string s in items)
                total += Math.Max(Theme.D(48), TextRenderer.MeasureText(s ?? "", Theme.Semi).Width + pad);
            return Math.Max(Theme.D(120), total);
        }

        void DoLayout()
        {
            if (goBtn == null) return;
            int W = ClientSize.Width, H = ClientSize.Height;
            int m = D(M), pad = D(PAD), key = D(KEY), row = D(ROW), gap = D(GAP);

            // header — keep BPM, theme, language and Change FLP on one line; widths follow text
            int btnH = row;
            int changeW = Math.Max(D(100), TextWidth(changeBtn.Text) + D(28));
            changeBtn.SetBounds(W - m - changeW, D(15), changeW, btnH);
            languageDd.SetBounds(changeBtn.Left - D(8) - D(100), D(15), D(100), btnH);
            themeDd.SetBounds(languageDd.Left - D(8) - D(100), D(15), D(100), btnH);
            bpmUnit.SetBounds(themeDd.Left - D(8) - D(34), D(15), D(34), btnH);
            bpmBox.SetBounds(bpmUnit.Left - D(4) - D(68), D(15), D(68), btnH);
            arrDd.SetBounds(bpmBox.Left - D(10) - D(170), D(15), D(170), btnH);
            int headRight = arrDd.Visible ? arrDd.Left : bpmBox.Left;
            titleLbl.SetBounds(m - D(2), D(7), Math.Max(D(100), headRight - m - D(16)), D(26));
            fileLbl.SetBounds(m, D(32), Math.Max(D(100), headRight - m - D(16)), D(18));

            int top = D(HEAD) + gap, bottom = H - D(FOOT) - gap;
            int bodyH = Math.Max(D(200), bottom - top);

            // channels column
            int leftW = D(LEFT);
            chCard.SetBounds(m, top, leftW, bodyH);
            int noneW = Math.Max(D(40), TextWidth(noneBtn.Text) + D(16));
            int allW = Math.Max(D(30), TextWidth(allBtn.Text) + D(16));
            noneBtn.SetBounds(leftW - pad - noneW + D(8), D(6), noneW, D(24));
            allBtn.SetBounds(noneBtn.Left - D(2) - allW, D(6), allW, D(24));
            chList.SetBounds(D(4), D(TOP), leftW - D(8), bodyH - D(TOP) - D(6));

            // tabbed column
            int x0 = m + leftW + gap, rw = Math.Max(D(460), W - x0 - m);
            tabCard.SetBounds(x0, top, rw, bodyH);
            tabs.SetBounds(D(4), D(2), rw - D(8), D(40));
            int pageTop = D(46), pw = rw - D(2), ph = Math.Max(D(100), bodyH - pageTop - D(4));
            foreach (Panel p in pages) p.SetBounds(D(1), pageTop, pw, ph);
            int valX = pad + key;

            // placement
            int y = D(12);
            clipKey.SetBounds(pad, y, key, row);
            clipVal.SetBounds(valX, y, pw - valX - pad, row);
            y += D(PITCH);
            startKey.SetBounds(pad, y, key, row);
            int startW = Math.Max(D(280), MeasureSegWidth(startSeg, row));
            startSeg.SetBounds(valX, y, startW, row);
            customBox.SetBounds(startSeg.Right + D(8), y, D(108), row);
            y += D(PITCH);
            destKey.SetBounds(pad, y, key, row);
            int destW = Math.Max(D(240), MeasureSegWidth(destSeg, row));
            destSeg.SetBounds(valX, y, destW, row);
            audioKey.SetBounds(destSeg.Right + D(16), y, Math.Max(D(44), TextWidth(audioKey.Text) + D(8)), row);
            audioToggle.SetBounds(audioKey.Right + D(4), y + (row - D(18)) / 2, D(34), D(18));
            chordKey.SetBounds(audioToggle.Right + D(16), y, Math.Max(D(90), TextWidth(chordKey.Text) + D(8)), row);
            chordToggle.SetBounds(chordKey.Right + D(4), y + (row - D(18)) / 2, D(34), D(18));
            y += D(PITCH);
            opKey.SetBounds(pad, y, key, row);
            opToggle.SetBounds(valX, y + (row - D(18)) / 2, D(34), D(18));
            int tmW = Math.Max(D(120), TextWidth(trackMotionBtn.Text) + D(28));
            trackMotionBtn.SetBounds(opToggle.Right + D(16), y, tmW, row);
            y += D(PITCH);

            // timing
            bool steps = song != null && SongHas(true), muted = song != null && song.HasMuted, notes = song != null && HasNotes();
            y = D(12);
            minDd.SetBounds(valX, y, D(120), row);
            toLbl.SetBounds(minDd.Right, y, D(28), row);
            maxDd.SetBounds(toLbl.Right, y, D(120), row);
            y = RowAt(y, true, lenKey, minDd, toLbl, maxDd);
            stepDd.SetBounds(valX, y, D(170), row);
            y = RowAt(y, steps, stepKey, stepDd);
            int longW = Math.Max(D(240), MeasureSegWidth(longSeg, row));
            longSeg.SetBounds(valX, y, longW, row);
            y = RowAt(y, true, longKey, longSeg);
            int mutedW = Math.Max(D(160), MeasureSegWidth(mutedSeg, row));
            mutedSeg.SetBounds(valX, y, mutedW, row);
            mutedHint.SetBounds(mutedSeg.Right + D(12), y, Math.Max(D(40), pw - mutedSeg.Right - D(12) - pad), row);
            RowAt(y, muted, mutedKey, mutedSeg, mutedHint);

            // notes
            bool posed = slideSeg.Value == Planner.SlidePop || slideSeg.Value == Planner.SlideToggle;
            y = D(12);
            int slideW = Math.Max(D(320), MeasureSegWidth(slideSeg, row));
            slideSeg.SetBounds(valX, y, slideW, row);
            easeKey.SetBounds(slideSeg.Right + D(8), y, Math.Max(D(40), TextWidth(easeKey.Text) + D(6)), row);
            easeBox.SetBounds(easeKey.Right + D(4), y, D(60), row);
            easeUnit.SetBounds(easeBox.Right + D(4), y, D(24), row);
            y = RowAt(y, notes, slideKey, slideSeg, easeKey, easeBox, easeUnit);
            easeKey.Visible = easeBox.Visible = easeUnit.Visible = notes && posed;
            int pitchW = Math.Max(D(240), MeasureSegWidth(pitchSeg, row));
            pitchSeg.SetBounds(valX, y, pitchW, row);
            rootKey.SetBounds(pitchSeg.Right + D(10), y, Math.Max(D(46), TextWidth(rootKey.Text) + D(6)), row);
            rootDd.SetBounds(rootKey.Right + D(6), y, D(82), row);
            y = RowAt(y, notes, pitchKey, pitchSeg, rootKey, rootDd);
            poseKey.SetBounds(pad, y + D(4), key, row);
            poseKey.Visible = notes;
            slidePose.SetBounds(valX, y, pw - valX - pad, Math.Max(D(120), ph - y - D(12)));
            slidePose.Visible = notes && posed;
            poseHint.SetBounds(valX, y, pw - valX - pad, row);
            poseHint.Visible = notes && !posed;
            notesEmpty.SetBounds(pad, D(12), pw - pad * 2, row);
            notesEmpty.Visible = !notes;

            // effects
            delPresetBtn.SetBounds(pw - pad - D(60), D(10), D(60), D(28));
            savePresetBtn.SetBounds(delPresetBtn.Left - D(6) - D(54), D(10), D(54), D(28));
            addFxBtn.SetBounds(pad, D(10), D(120), D(28));
            int presetX = Math.Max(addFxBtn.Right + D(8), savePresetBtn.Left - D(6) - D(180));
            presetDd.SetBounds(presetX, D(10), Math.Max(D(60), savePresetBtn.Left - D(6) - presetX), D(28));
            fxPanel.SetBounds(D(8), D(48), pw - D(16), Math.Max(D(40), ph - D(56)));
            LayoutRows();

            // footer — width follows translated label text
            int goW = Math.Max(D(100), TextWidth(goBtn.Text) + D(36));
            int cancelW = Math.Max(D(80), TextWidth(cancelBtn.Text) + D(28));
            goBtn.SetBounds(W - m - goW, H - D(FOOT) + D(12), goW, D(34));
            cancelBtn.SetBounds(goBtn.Left - D(8) - cancelW, goBtn.Top, cancelW, D(34));
            summaryLbl.SetBounds(m, H - D(FOOT) + D(18), Math.Max(D(50), cancelBtn.Left - m - D(16)), D(22));
        }

        bool HasNotes()
        {
            foreach (Part p in song.Parts) if (!p.Clips) return true;
            return false;
        }

        bool SongHas(bool steps)
        {
            foreach (Part p in song.Parts) if (steps ? p.HasSteps : p.HasSlides) return true;
            return false;
        }

        void LayoutRows()
        {
            if (fxPanel == null) return;
            int rowH = D(36), gap = D(4);
            int contentH = rows.Count * (rowH + gap) - (rows.Count > 0 ? gap : 0);
            int w = fxPanel.Width - (contentH > fxPanel.Height ? SystemInformation.VerticalScrollBarWidth + D(2) : 0);
            int y = fxPanel.AutoScrollPosition.Y;
            foreach (EffectRow r in rows)
            {
                r.SetBounds(0, y, Math.Max(D(200), w), rowH);
                y += rowH + gap;
            }
            fxEmpty.SetBounds(0, 0, fxPanel.Width, fxPanel.Height);
            fxEmpty.Visible = rows.Count == 0;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (Pen p = new Pen(Theme.Border))
            {
                e.Graphics.DrawLine(p, 0, D(HEAD), ClientSize.Width, D(HEAD));
                e.Graphics.DrawLine(p, 0, ClientSize.Height - D(FOOT), ClientSize.Width, ClientSize.Height - D(FOOT));
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.DarkTitleBar(Handle);
        }

        // ---------------------------------------------------------------- state

        void SetProject(FlpProject f, List<string> checkedIds, string arrangement)
        {
            flp = f;
            arrDd.Items.Clear();
            foreach (Song s in f.Arrangements) arrDd.Items.Add(s.Arrangement.Length > 0 ? s.Arrangement : "Arrangement");
            int pick = f.Current;
            if (!string.IsNullOrEmpty(arrangement))
                for (int i = 0; i < f.Arrangements.Count; i++)
                    if (f.Arrangements[i].Arrangement == arrangement) pick = i;
            arrDd.SetValueSilently(pick);
            arrDd.Visible = f.Arrangements.Count > 1;
            tips.SetToolTip(changeBtn, f.Path);
            SetSong(f.Arrangements[pick], checkedIds);
        }

        void SetSong(Song s, List<string> checkedIds)
        {
            List<string> keep = checkedIds;
            if (keep == null && song != null)
            {
                keep = new List<string>();
                for (int i = 0; i < picked.Length; i++) if (picked[i]) keep.Add(song.Parts[i].Id);
            }
            song = s;
            matched.Clear();
            foreach (Part p in s.Parts)
            {
                SourceClip c = subclips.Match(p);
                if (c != null) matched[p] = c;
            }
            picked = new bool[s.Parts.Count];
            for (int i = 0; i < picked.Length; i++)
                picked[i] = (keep != null && keep.Contains(s.Parts[i].Id)) || (keep == null && matched.ContainsKey(s.Parts[i]));
            if (s.Parts.Count == 1) picked[0] = true;

            fileLbl.Text = s.FileName + "   ·   " + s.Parts.Count + (s.Parts.Count == 1 ? " channel" : " channels") +
                (s.TempoVaries ? "   ·   tempo automation" : "") +
                (flp != null && flp.Version.Length > 0 ? "   ·   FL " + flp.Version : "");
            bpmBox.Value = Math.Round(s.Bpm, 3);
            bpmShown = bpmBox.Value;
            chList.SetParts(s.Parts, picked);
            UpdateSummary();
            DoLayout();
        }

        void SetAllPicked(bool on)
        {
            for (int i = 0; i < picked.Length; i++) picked[i] = on;
            chList.Invalidate();
            UpdateSummary();
        }

        void ChangeFlp()
        {
            string path = Ui.PickFlp(this, song.Path);
            if (path == null) return;
            try { SetProject(FlpProject.Load(path), null, null); }
            catch (UserError ex) { Ui.Warn(this, ex.Message); }
        }

        void SyncHints()
        {
            // clip line: the timeline clip, plus how many channels found their own subclip
            string clip = source != null ? source.Name + "   ·   " + Seconds(source.LengthMs) : "None selected on the timeline";
            if (source != null && source.SelectedCount > 1) clip += "   ·   first of " + source.SelectedCount;
            if (matched.Count > 0) clip += "   ·   " + matched.Count + (matched.Count == 1 ? " subclip" : " subclips") + " matched";
            clipVal.Text = clip;
            clipVal.ForeColor = source != null || matched.Count > 0 ? Theme.Text : Theme.Danger;
            tips.SetToolTip(clipVal, "Channels use the clip selected on the timeline, unless a Project Media subclip is named after the channel or its sample.");

            bool anyAudio = source != null && source.HasAudio;
            foreach (SourceClip c in matched.Values) anyAudio |= c.HasAudio;
            audioToggle.Enabled = anyAudio;
            tips.SetToolTip(audioToggle, !anyAudio ? "The clip has no audio grouped with it." :
                audioToggle.Checked ? "Copies the clip's audio too, grouped, on a track below each video track." : "Video only.");
            tips.SetToolTip(destSeg, destSeg.Value == 0 ? "Sunviz creates separate video tracks at the top of the timeline." :
                targetTrack != null ? "Everything on “" + targetName + "”." : "Select a video track first.");

            tips.SetToolTip(stepDd, stepDd.Value == Planner.StepUntilNext ? "Each step lasts until the channel's next hit." :
                stepDd.Value == Planner.StepSample ? "Each step lasts as long as its sample." : "Each step lasts " + Planner.StepNames[stepDd.Value] + ".");
            tips.SetToolTip(slideSeg,
                slideSeg.Value == Planner.SlideNewClip ? "New clip: slides start their own clip, like normal notes." :
                slideSeg.Value == Planner.SlideContinue ? "Continue: the clip keeps playing through the slide, no cue." :
                slideSeg.Value == Planner.SlidePop ? "Pop: at each slide the picture jumps to the slide pose, then eases back." :
                "Toggle: each slide switches the slide pose on or off, and the state carries on to the next clips.");
            tips.SetToolTip(easeBox, slideSeg.Value == Planner.SlidePop ? "How long a pop takes to settle back." : "How long the switch takes. 0 = instant.");
            int lang = languageDd == null ? 0 : Math.Max(0, Math.Min(2, languageDd.Value));
            string[] longHintsRu = {
                "Продлить: клип продолжает играть после своего конца.",
                "Заморозить: клип удерживает последний кадр.",
                "Растянуть: клип замедляется, чтобы заполнить ноту."
            };
            string[] longHintsEs = {
                "Extender: el clip sigue reproduciéndose tras su final.",
                "Congelar: el clip mantiene su último fotograma.",
                "Estirar: el clip se ralentiza para llenar la nota."
            };
            int li = Math.Max(0, Math.Min(2, longSeg.Value));
            tips.SetToolTip(longSeg, lang == 1 ? longHintsRu[li] : lang == 2 ? longHintsEs[li] : LongHints[li]);
            if (opToggle.Checked)
                tips.SetToolTip(opToggle, lang == 1
                    ? "Прозрачность следует velocity (самая громкая нота канала = 100%)."
                    : lang == 2
                    ? "La opacidad sigue la velocity (la nota más fuerte del canal = 100%)."
                    : "Opacity follows velocity (loudest note in each channel = 100%).");
            else
                tips.SetToolTip(opToggle, lang == 1
                    ? "Все клипы на 100% непрозрачности, без изменений по паттерну."
                    : lang == 2
                    ? "Todos los clips al 100% de opacidad, sin cambios por el patrón."
                    : "Every clip at full opacity.");
            if (chordToggle != null)
                tips.SetToolTip(chordToggle, lang == 1
                    ? "Вкл: каждая нота аккорда (и пересекающиеся ноты) уходит на свой видео-трек — полифония без наложения клипов. Выкл: аккорд схлопывается в один клип (самая громкая нота, наибольшая длина)."
                    : lang == 2
                    ? "Activado: cada nota de un acorde (y notas solapadas) va a su propia pista de vídeo — polifonía sin superponer clips. Desactivado: el acorde se fusiona en un solo clip (la nota más fuerte, la duración más larga)."
                    : "On: each note in a chord (and any overlapping notes) goes to its own video track — polyphony without stacking clips. Off: a chord collapses to one clip (loudest note, longest length).");
            if (pitchSeg.Value == Planner.PitchShift)
                tips.SetToolTip(pitchSeg, lang == 1
                    ? "Сдвиг: аудио транспонируется (±24 полутона); скорость и длина клипа не меняются."
                    : lang == 2
                    ? "Desplazar: el audio se transpón (±24 semitonos); velocidad y duración no cambian."
                    : "Shift: the audio is pitched (±24 semitones); clip speed and length stay as they are.");
            else if (pitchSeg.Value == Planner.PitchResample)
                tips.SetToolTip(pitchSeg, lang == 1
                    ? "Ресэмпл: клип ускоряется/замедляется до ноты (видео и аудио вместе)."
                    : lang == 2
                    ? "Remuestrear: el clip va más rápido o lento hasta la nota (vídeo y audio juntos)."
                    : "Resample: each clip plays faster or slower to reach its note, video and audio together (like a sampler).");
            else
                tips.SetToolTip(pitchSeg, lang == 1
                    ? "Выкл: каждый клип играет как записан."
                    : lang == 2
                    ? "Apagado: cada clip se reproduce tal cual."
                    : "Off: every clip plays as recorded.");

            if (song != null && song.HasMuted)
            {
                List<string> bits = new List<string>();
                if (song.MutedTracks.Count > 0)
                    bits.Add(song.MutedTracks.Count == 1 ? "“" + song.MutedTracks[0] + "”" : song.MutedTracks.Count + " tracks");
                if (song.MutedClips > 0) bits.Add(song.MutedClips + (song.MutedClips == 1 ? " clip" : " clips"));
                mutedHint.Text = string.Join(" + ", bits.ToArray());
            }
            customBox.Visible = startSeg.Value == 2;
        }

        void UpdateSummary()
        {
            if (goBtn == null || song == null) return;
            SyncHints();
            int channels = 0, clips = 0, orphans = 0;
            for (int i = 0; i < picked.Length; i++)
                if (picked[i])
                {
                    channels++;
                    clips += song.Parts[i].CountHits(mutedSeg.Value == 1);
                    if (source == null && !matched.ContainsKey(song.Parts[i])) orphans++;
                }
            bool canGo = channels > 0 && orphans == 0 && (destSeg.Value == 0 || targetTrack != null);
            goBtn.Enabled = canGo;
            summaryLbl.ForeColor = Theme.Dim;
            if (channels == 0) { summaryLbl.Text = "Tick at least one channel."; return; }
            if (orphans > 0)
            {
                summaryLbl.ForeColor = Theme.Danger;
                summaryLbl.Text = orphans + (orphans == 1 ? " ticked channel has" : " ticked channels have") + " no clip — select one on the timeline.";
                return;
            }
            if (destSeg.Value == 1 && targetTrack == null)
            {
                summaryLbl.ForeColor = Theme.Danger;
                summaryLbl.Text = "Select a video track to place everything on.";
                return;
            }
            string where = destSeg.Value == 0 ? (channels == 1 ? "1 new track" : channels + " new tracks") : "“" + targetName + "”";
            summaryLbl.Text = channels + (channels == 1 ? " channel" : " channels") + "  →  " + where +
                "   ·   " + clips + (clips == 1 ? " clip" : " clips") +
                (pitchSeg.Value == Planner.PitchShift && !(audioToggle.Checked && audioToggle.Enabled) ? "   ·   Shift needs Audio on" : "");
        }

        void Generate()
        {
            CommitFields(this);
            if (!goBtn.Enabled) return;
            DialogResult = DialogResult.OK;
        }

        /// <summary>Applies whatever is typed in any box, even if it still has focus.</summary>
        static void CommitFields(Control root)
        {
            foreach (Control c in root.Controls)
            {
                Field f = c as Field;
                if (f != null) f.CommitNow();
                else CommitFields(c);
            }
        }

        public Job BuildJob()
        {
            Job j = new Job();
            j.Song = song;
            j.Default = source;
            for (int i = 0; i < picked.Length; i++)
                if (picked[i])
                {
                    Part p = song.Parts[i];
                    j.Parts.Add(p);
                    SourceClip c;
                    if (matched.TryGetValue(p, out c)) j.Sources[p] = c;
                }
            j.StartMs = startSeg.Value == 0 ? 0 : startSeg.Value == 1 ? cursorMs : customBox.Milliseconds;
            j.NewTracks = true; // Sunviz always creates dedicated tracks at the top of the timeline.
            j.Target = targetTrack;
            j.MinLen = minDd.Value;
            j.MaxLen = maxDd.Value;
            j.StepLen = stepDd.Value;
            j.SlideMode = slideSeg.Value;
            j.SlidePose = slidePose.Value;
            j.SlideEaseMs = easeBox.Value;
            j.PitchMode = pitchSeg.Value;
            j.Root = Planner.RootLow + Math.Max(0, rootDd.Value);
            j.IncludeMuted = mutedSeg.Value == 1;
            j.Audio = audioToggle.Checked && audioToggle.Enabled;
            j.LongMode = longSeg.Value;
            j.Velocity = opToggle.Checked;
            j.ChordMultitrack = chordToggle.Checked;
            j.TrackMotion = trackMotionSpec != null ? trackMotionSpec.Clone() : new TrackMotionSpec();
            bool retimed = bpmBox.Value > 0 && Math.Abs(bpmBox.Value - bpmShown) > 1e-9;
            j.Scale = retimed ? bpmShown / bpmBox.Value : 1;
            foreach (EffectSpec e in effects) j.Effects.Add(e.Clone());
            return j;
        }

        public void SaveTo(Settings st)
        {
            st.LastFlp = song.Path;
            st.Arrangement = song.Arrangement;
            st.StepLen = stepDd.Value;
            st.SlideMode = slideSeg.Value;
            st.SlidePose = slidePose.Value;
            st.SlideEaseMs = easeBox.Value;
            st.PitchMode = pitchSeg.Value;
            st.Root = Planner.RootLow + Math.Max(0, rootDd.Value);
            st.Tab = tabs.Value;
            st.IncludeMuted = mutedSeg.Value == 1;
            if (audioToggle.Enabled) st.Audio = audioToggle.Checked;
            st.StartMode = startSeg.Value;
            st.CustomStart = TimeField.Format(customBox.Milliseconds);
            st.Destination = destSeg.Value;
            st.MinLen = minDd.Value;
            st.MaxLen = maxDd.Value;
            st.LongMode = longSeg.Value;
            st.Velocity = opToggle.Checked;
            st.ChordMultitrack = chordToggle.Checked;
            st.TrackMotion = trackMotionSpec != null ? trackMotionSpec.Clone() : new TrackMotionSpec();
            st.Preset = presetDd.Value >= 0 ? presetDd.Items[presetDd.Value] : "";
            st.Checked.Clear();
            for (int i = 0; i < picked.Length; i++) if (picked[i]) st.Checked.Add(song.Parts[i].Id);
            st.Effects.Clear();
            foreach (EffectSpec e in effects) st.Effects.Add(e.Clone());
            if (WindowState == FormWindowState.Normal)
            {
                st.WinW = (int)Math.Round(ClientSize.Width / Theme.S);
                st.WinH = (int)Math.Round(ClientSize.Height / Theme.S);
            }
        }

        void OpenTrackMotion()
        {
            int lang = languageDd == null ? 0 : Math.Max(0, Math.Min(2, languageDd.Value));
            int fw = FrameRef.Width > 0 ? FrameRef.Width : 1920;
            int fh = FrameRef.Height > 0 ? FrameRef.Height : 1080;
            using (TrackMotionForm dlg = new TrackMotionForm(trackMotionSpec, fw, fh, lang))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    trackMotionSpec = dlg.Result.Clone();
                    UpdateTrackMotionButton();
                }
            }
        }

        void UpdateTrackMotionButton()
        {
            if (trackMotionBtn == null) return;
            int lang = languageDd == null ? 0 : Math.Max(0, Math.Min(2, languageDd.Value));
            string baseName = lang == 1 ? "Track Motion…" : lang == 2 ? "Track Motion…" : "Track Motion…";
            if (trackMotionSpec != null && trackMotionSpec.Enabled)
                trackMotionBtn.Text = baseName.TrimEnd('…', '.') + " ●";
            else
                trackMotionBtn.Text = baseName;
            try { DoLayout(); } catch { }
        }

        // ---------------------------------------------------------------- effects list

        void RebuildRows()
        {
            fxPanel.SuspendLayout();
            foreach (EffectRow r in rows) { fxPanel.Controls.Remove(r); r.Dispose(); }
            rows.Clear();
            fxPanel.AutoScrollPosition = new Point(0, 0);
            foreach (EffectSpec e in effects)
            {
                EffectRow r = new EffectRow(e, tips);
                r.RemoveRequested += delegate (object s, EventArgs a)
                {
                    EffectSpec gone = ((EffectRow)s).Spec;
                    BeginInvoke(new MethodInvoker(delegate { effects.Remove(gone); RebuildRows(); }));
                };
                rows.Add(r);
                fxPanel.Controls.Add(r);
            }
            LayoutRows();
            fxPanel.ResumeLayout();
        }

        void ShowAddMenu()
        {
            int lang = languageDd == null ? 0 : Math.Max(0, Math.Min(2, languageDd.Value));
            ContextMenuStrip menu = Theme.MakeMenu();
            for (int g = 0; g < FxInfo.Groups.Length; g++)
            {
                if (g > 0) menu.Items.Add(new ToolStripSeparator());
                ToolStripLabel head = new ToolStripLabel(TrGroup(FxInfo.GroupNames[g], lang));
                head.Font = Theme.Caption;
                head.ForeColor = Theme.Faint;
                head.Padding = new Padding(D(4), D(4), 0, 0);
                menu.Items.Add(head);
                foreach (Fx type in FxInfo.Groups[g])
                {
                    Fx t = type;
                    bool used = false;
                    foreach (EffectSpec e in effects) if (e.Type == t) used = true;
                    ToolStripMenuItem item = new ToolStripMenuItem(TrFxName(t, lang));
                    item.Enabled = !used;
                    item.ShortcutKeyDisplayString = used ? Tr("already added", lang) : TrFxShort(t, lang);
                    item.ShowShortcutKeys = true;
                    item.Padding = new Padding(D(6), D(3), D(6), D(3));
                    item.Click += delegate
                    {
                        effects.Add(EffectSpec.Create(t));
                        RebuildRows();
                        fxPanel.ScrollControlIntoView(rows[rows.Count - 1]);
                        LayoutRows();
                    };
                    menu.Items.Add(item);
                }
            }
            menu.ShowItemToolTips = false;
            menu.Closed += delegate { BeginInvoke(new MethodInvoker(menu.Dispose)); };
            menu.Show(addFxBtn, new Point(0, addFxBtn.Height + D(2)));
        }

        static string Tr(string en, int lang)
        {
            if (lang <= 0) return en;
            // minimal inline map for menu strings
            if (en == "already added") return lang == 1 ? "уже добавлено" : "ya añadido";
            return en;
        }

        static string TrGroup(string en, int lang)
        {
            if (lang <= 0) return en;
            if (en == "MOTION") return lang == 1 ? "ДВИЖЕНИЕ" : "MOVIMIENTO";
            if (en == "COLOR") return lang == 1 ? "ЦВЕТ" : "COLOR";
            if (en == "LIGHT & TIME") return lang == 1 ? "СВЕТ И ВРЕМЯ" : "LUZ Y TIEMPO";
            return en;
        }

        static string TrFxName(Fx t, int lang)
        {
            if (lang <= 0) return FxInfo.Name(t);
            string en = FxInfo.Name(t);
            string[] ru = null, es = null;
            switch (t)
            {
                case Fx.PanCrop: ru = new[] { "Pan/Crop" }; es = new[] { "Pan/Crop" }; break;
                case Fx.SemiPanCrop: ru = new[] { "Полуручной Pan/Crop" }; es = new[] { "Pan/Crop semi-manual" }; break;
                case Fx.Zoom: ru = new[] { "Масштаб" }; es = new[] { "Zoom" }; break;
                case Fx.Rotate: ru = new[] { "Поворот" }; es = new[] { "Rotar" }; break;
                case Fx.Move: ru = new[] { "Сдвиг" }; es = new[] { "Mover" }; break;
                case Fx.Flip: ru = new[] { "Отражение" }; es = new[] { "Voltear" }; break;
                case Fx.Hue: ru = new[] { "Оттенок" }; es = new[] { "Tono" }; break;
                case Fx.HueSteps: ru = new[] { "Шаги оттенка" }; es = new[] { "Pasos de tono" }; break;
                case Fx.Saturation: ru = new[] { "Насыщенность" }; es = new[] { "Saturación" }; break;
                case Fx.Contrast: ru = new[] { "Контраст" }; es = new[] { "Contraste" }; break;
                case Fx.Negative: ru = new[] { "Негатив" }; es = new[] { "Negativo" }; break;
                case Fx.Greyscale: ru = new[] { "Ч/б" }; es = new[] { "Escala grises" }; break;
                case Fx.Flash: ru = new[] { "Вспышка" }; es = new[] { "Flash" }; break;
                case Fx.Fade: ru = new[] { "Затухание" }; es = new[] { "Fundido" }; break;
                case Fx.Blur: ru = new[] { "Размытие" }; es = new[] { "Desenfoque" }; break;
                case Fx.Reverse: ru = new[] { "Реверс" }; es = new[] { "Reversa" }; break;
            }
            if (lang == 1 && ru != null) return ru[0];
            if (lang == 2 && es != null) return es[0];
            return en;
        }

        static string TrFxShort(Fx t, int lang)
        {
            if (lang <= 0) return FxInfo.Short(t);
            switch (t)
            {
                case Fx.PanCrop: return lang == 1 ? "ключевые кадры, как Pan/Crop" : "fotogramas clave, como Pan/Crop";
                case Fx.SemiPanCrop: return lang == 1 ? "затухание, свечение, размер, поворот, сдвиг" : "fundido, brillo, tamaño, rotación, desplazamiento";
                case Fx.Zoom: return lang == 1 ? "масштаб на каждую ноту" : "escala en cada nota";
                case Fx.Rotate: return lang == 1 ? "поворот на каждую ноту" : "giro en cada nota";
                case Fx.Move: return lang == 1 ? "сдвиг на каждую ноту" : "desplazamiento en cada nota";
                case Fx.Flip: return lang == 1 ? "отражение по нотам" : "volteo por nota";
                case Fx.Fade: return lang == 1 ? "затухание клипа" : "fundido de cada clip";
                case Fx.Flash: return lang == 1 ? "вспышка с затуханием" : "destello que se desvanece";
                case Fx.Hue: return lang == 1 ? "сдвиг оттенка" : "barrido de tono";
                case Fx.HueSteps: return lang == 1 ? "новый цвет на ноту" : "nuevo color por nota";
                case Fx.Saturation: return lang == 1 ? "насыщенность по нотам" : "saturación por nota";
                case Fx.Contrast: return lang == 1 ? "контраст по нотам" : "contraste por nota";
                case Fx.Blur: return lang == 1 ? "размытие по нотам" : "desenfoque por nota";
                case Fx.Negative: return lang == 1 ? "негатив по паттерну" : "negativo por patrón";
                case Fx.Greyscale: return lang == 1 ? "ч/б по паттерну" : "b/n por patrón";
                case Fx.Reverse: return lang == 1 ? "реверс по паттерну" : "reverso por patrón";
            }
            return FxInfo.Short(t);
        }

        // ---------------------------------------------------------------- presets

        void RefreshPresets(string select)
        {
            List<string> names = Settings.PresetNames();
            presetDd.Items.Clear();
            presetDd.Items.AddRange(names);
            presetDd.SetValueSilently(select == null ? -1 : names.FindIndex(delegate (string n) { return string.Equals(n, select, StringComparison.CurrentCultureIgnoreCase); }));
            delPresetBtn.Enabled = presetDd.Value >= 0;
        }

        void LoadPreset()
        {
            delPresetBtn.Enabled = presetDd.Value >= 0;
            if (presetDd.Value < 0) return;
            try
            {
                List<EffectSpec> list = Settings.LoadPreset(presetDd.Items[presetDd.Value]);
                effects.Clear();
                effects.AddRange(list);
                RebuildRows();
            }
            catch (Exception ex) { Ui.Warn(this, "Couldn't load that preset.\n\n" + ex.Message); }
        }

        void SavePreset()
        {
            CommitFields(fxPanel);
            string current = presetDd.Value >= 0 ? presetDd.Items[presetDd.Value] : "";
            string name = InputDialog.Ask(this, "Save preset", "Preset name", current.Length > 0 ? current : "My preset");
            if (name == null) return;
            name = Settings.CleanName(name);
            if (name.Length == 0) return;
            if (!string.Equals(name, current, StringComparison.CurrentCultureIgnoreCase) && Settings.PresetExists(name) &&
                !Ui.Confirm(this, "Replace the preset \u201C" + name + "\u201D?")) return;
            try
            {
                Settings.SavePreset(name, effects);
                RefreshPresets(name);
            }
            catch (Exception ex) { Ui.Warn(this, "Couldn't save the preset.\n\n" + ex.Message); }
        }

        void DeletePreset()
        {
            if (presetDd.Value < 0) return;
            string name = presetDd.Items[presetDd.Value];
            if (!Ui.Confirm(this, "Delete the preset \u201C" + name + "\u201D?")) return;
            try { Settings.DeletePreset(name); }
            catch (Exception ex) { Ui.Warn(this, "Couldn't delete the preset.\n\n" + ex.Message); }
            RefreshPresets(null);
        }
    }

    // =========================================================================================
    //  Track Motion editor (Sunviz-themed, applies via VEGAS TrackMotion API)
    // =========================================================================================

    internal sealed class TrackMotionForm : Form
    {
        readonly int frameW, frameH, lang;
        readonly TrackMotionSpec work;
        readonly List<string> presetNames = new List<string>();
        NumBox xBox, yBox, wBox, hBox, angBox, rotBox, offXBox, offYBox;
        NumBox shX, shY, shBlur, shAlpha, shW, shH;
        Toggle enableToggle, shadowToggle;
        Dropdown presetDd;
        WorkspaceView workspace;
        Btn okBtn, cancelBtn, resetBtn, savePresetBtn, delPresetBtn;
        Label titleLbl;
        Segmented modeTabs; // Position | 2D Shadow
        int mode; // 0 position, 1 shadow
        bool snapOn = true, lockAspect, preventMove, preventScale, scaleAboutCenter = true, gridMoveOn, rotationOn = true;
        double gridSpacing = 8, rotSnap = 5;
        NumBox gridColsBox, gridRowsBox;
        Dropdown layoutGridDd;
        Btn fitGridBtn, snapGridBtn;
        NumBox gridBox, rotSnapBox;
        Toggle snapToggle, lockAspectToggle, preventMoveToggle, preventScaleToggle, scaleCenterToggle, gridMoveToggle, rotationToggle;

        static string PresetDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Sunviz", "trackmotion"); }
        }

        public TrackMotionSpec Result { get { return work; } }

        public TrackMotionForm(TrackMotionSpec src, int frameW, int frameH, int lang)
        {
            this.frameW = frameW > 0 ? frameW : 1920;
            this.frameH = frameH > 0 ? frameH : 1080;
            this.lang = lang;
            work = src != null ? src.Clone() : new TrackMotionSpec();
            // 2D Shadow was removed from Track Motion. Ignore any legacy saved shadow values.
            work.Shadow = false;
            if (work.Width < 2) work.Width = this.frameW;
            if (work.Height < 2) work.Height = this.frameH;

            Text = T("Track Motion", "Track Motion", "Track Motion");
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Base;
            MinimumSize = new Size(Theme.D(820), Theme.D(560));
            ClientSize = new Size(Theme.D(960), Theme.D(640));
            DoubleBuffered = true;

            // Top bar: enable + presets
            enableToggle = new Toggle();
            enableToggle.Checked = work.Enabled;
            enableToggle.Changed += delegate { work.Enabled = enableToggle.Checked; workspace.Invalidate(); };
            Controls.Add(enableToggle);

            LoadPresetList();
            presetDd = new Dropdown(presetNames.ToArray());
            if (presetNames.Count > 0)
            {
                int ix = presetNames.IndexOf(work.Preset ?? "");
                presetDd.SetValueSilently(ix >= 0 ? ix : 0);
            }
            presetDd.Changed += delegate { if (presetDd.Value >= 0) LoadPreset(presetNames[presetDd.Value]); };
            Controls.Add(presetDd);

            savePresetBtn = new Btn(T("Save", "Сохр.", "Guardar"), BtnKind.Secondary);
            savePresetBtn.Click += delegate { SavePreset(); };
            Controls.Add(savePresetBtn);
            delPresetBtn = new Btn(T("Delete", "Удал.", "Eliminar"), BtnKind.Secondary);
            delPresetBtn.Click += delegate { DeletePreset(); };
            Controls.Add(delPresetBtn);

            // Track Motion editor intentionally exposes position/scale/rotation only.
            // 2D Shadow is not supported reliably by the VEGAS TrackMotion API.
            modeTabs = new Segmented(T("Position", "Позиция", "Posición"));
            mode = 0; modeTabs.Value = 0;
            modeTabs.Changed += delegate { mode = 0; LayoutForm(); workspace.Invalidate(); };
            Controls.Add(modeTabs);

            // Numeric fields
            xBox = MkNum(work.X, -20000, 20000, 1, 1, delegate { work.X = xBox.Value; workspace.Invalidate(); });
            yBox = MkNum(work.Y, -20000, 20000, 1, 1, delegate { work.Y = yBox.Value; workspace.Invalidate(); });
            wBox = MkNum(work.Width, 1, 40000, 1, 1, delegate { work.Width = wBox.Value; workspace.Invalidate(); });
            hBox = MkNum(work.Height, 1, 40000, 1, 1, delegate { work.Height = hBox.Value; workspace.Invalidate(); });
            angBox = MkNum(work.Angle, -360, 360, 0.1, 1, delegate { work.Angle = angBox.Value; workspace.Invalidate(); });
            rotBox = MkNum(work.RotZ, -360, 360, 0.1, 1, delegate { work.RotZ = rotBox.Value; workspace.Invalidate(); });
            offXBox = MkNum(work.RotOffX, -20000, 20000, 1, 1, delegate { work.RotOffX = offXBox.Value; workspace.Invalidate(); });
            offYBox = MkNum(work.RotOffY, -20000, 20000, 1, 1, delegate { work.RotOffY = offYBox.Value; workspace.Invalidate(); });

            snapToggle = new Toggle(); snapToggle.Checked = true;
            snapToggle.Changed += delegate { snapOn = snapToggle.Checked; };
            Controls.Add(snapToggle);
            lockAspectToggle = new Toggle();
            lockAspectToggle.Changed += delegate { lockAspect = lockAspectToggle.Checked; };
            Controls.Add(lockAspectToggle);
            preventMoveToggle = new Toggle();
            preventMoveToggle.Changed += delegate { preventMove = preventMoveToggle.Checked; };
            Controls.Add(preventMoveToggle);
            preventScaleToggle = new Toggle();
            preventScaleToggle.Changed += delegate { preventScale = preventScaleToggle.Checked; };
            Controls.Add(preventScaleToggle);
            scaleCenterToggle = new Toggle(); scaleCenterToggle.Checked = true;
            scaleCenterToggle.Changed += delegate { scaleAboutCenter = scaleCenterToggle.Checked; };
            Controls.Add(scaleCenterToggle);
            gridMoveToggle = new Toggle(); gridMoveToggle.Checked = false;
            gridMoveToggle.Changed += delegate { gridMoveOn = gridMoveToggle.Checked; };
            Controls.Add(gridMoveToggle);
            rotationToggle = new Toggle(); rotationToggle.Checked = work.RotationEnabled;
            rotationToggle.Changed += delegate { rotationOn = rotationToggle.Checked; work.RotationEnabled = rotationOn; angBox.Enabled = rotationOn; rotBox.Enabled = rotationOn; offXBox.Enabled = rotationOn; offYBox.Enabled = rotationOn; workspace.Invalidate(); };
            Controls.Add(rotationToggle);
            angBox.Enabled = rotBox.Enabled = offXBox.Enabled = offYBox.Enabled = rotationOn;
            gridBox = MkNum(8, 1, 200, 1, 0, delegate { gridSpacing = Math.Max(1, gridBox.Value); workspace.Invalidate(); });
            rotSnapBox = MkNum(5, 0, 90, 1, 0, delegate { rotSnap = Math.Max(0, rotSnapBox.Value); });

            string[] gridPresets = new string[] {
                "1 × 1", "2 × 2", "3 × 3", "4 × 4", "5 × 5", "6 × 6",
                "1 × 2", "2 × 1", "2 × 3", "3 × 2", "3 × 4", "4 × 3",
                T("Custom…", "Своя…", "Personalizada…")
            };
            layoutGridDd = new Dropdown(gridPresets);
            // select matching preset
            {
                string cur = work.GridCols + " × " + work.GridRows;
                int gix = Array.IndexOf(gridPresets, cur.Replace("×", "×")); // same
                // manual match
                gix = -1;
                for (int gi = 0; gi < gridPresets.Length - 1; gi++)
                {
                    string[] parts = gridPresets[gi].Split(new char[] { '×', 'x', 'X' });
                    if (parts.Length == 2)
                    {
                        int c, r;
                        if (int.TryParse(parts[0].Trim(), out c) && int.TryParse(parts[1].Trim(), out r)
                            && c == work.GridCols && r == work.GridRows) { gix = gi; break; }
                    }
                }
                layoutGridDd.SetValueSilently(gix >= 0 ? gix : gridPresets.Length - 1);
            }
            layoutGridDd.Changed += delegate { ApplyLayoutGridPreset(); };
            Controls.Add(layoutGridDd);
            gridColsBox = MkNum(Math.Max(1, work.GridCols), 1, 32, 1, 0, delegate {
                work.GridCols = Math.Max(1, (int)Math.Round(gridColsBox.Value));
                workspace.Invalidate();
            });
            gridRowsBox = MkNum(Math.Max(1, work.GridRows), 1, 32, 1, 0, delegate {
                work.GridRows = Math.Max(1, (int)Math.Round(gridRowsBox.Value));
                workspace.Invalidate();
            });
            fitGridBtn = new Btn(T("Fit cell", "В ячейку", "A celda"), BtnKind.Secondary);
            fitGridBtn.Click += delegate { FitToNearestCell(); };
            Controls.Add(fitGridBtn);
            snapGridBtn = new Btn(T("Snap to grid", "К сетке", "A la cuadrícula"), BtnKind.Secondary);
            snapGridBtn.Click += delegate { SnapBoxToGrid(); };
            Controls.Add(snapGridBtn);

            shadowToggle = new Toggle();
            shadowToggle.Checked = work.Shadow;
            shadowToggle.Changed += delegate { work.Shadow = shadowToggle.Checked; workspace.Invalidate(); };
            Controls.Add(shadowToggle);
            shX = MkNum(work.ShadowX, -2000, 2000, 1, 1, delegate { work.ShadowX = shX.Value; workspace.Invalidate(); });
            shY = MkNum(work.ShadowY, -2000, 2000, 1, 1, delegate { work.ShadowY = shY.Value; workspace.Invalidate(); });
            shBlur = MkNum(work.ShadowBlur, 0, 200, 1, 0, delegate { work.ShadowBlur = shBlur.Value; });
            shAlpha = MkNum(work.ShadowAlpha, 0, 100, 1, 0, delegate { work.ShadowAlpha = shAlpha.Value; workspace.Invalidate(); });
            shW = MkNum(work.ShadowWidth, 1, 40000, 1, 1, delegate { work.ShadowWidth = shW.Value; workspace.Invalidate(); });
            shH = MkNum(work.ShadowHeight, 1, 40000, 1, 1, delegate { work.ShadowHeight = shH.Value; workspace.Invalidate(); });

            workspace = new WorkspaceView(this);
            Controls.Add(workspace);

            resetBtn = new Btn(T("Reset", "Сброс", "Restablecer"), BtnKind.Secondary);
            resetBtn.Click += delegate { ResetFull(); };
            Controls.Add(resetBtn);
            cancelBtn = new Btn(T("Cancel", "Отмена", "Cancelar"), BtnKind.Secondary);
            cancelBtn.DialogResult = DialogResult.Cancel;
            Controls.Add(cancelBtn);
            okBtn = new Btn(T("Apply", "Применить", "Aplicar"), BtnKind.Primary);
            okBtn.DialogResult = DialogResult.OK;
            Controls.Add(okBtn);
            AcceptButton = okBtn;
            CancelButton = cancelBtn;

            Resize += delegate { LayoutForm(); };
            LayoutForm();
            try { Native.DarkTitleBar(Handle); } catch { }
        }

        NumBox MkNum(double v, double lo, double hi, double step, int dec, MethodInvoker onChange)
        {
            NumBox n = new NumBox(v, lo, hi, step, dec);
            n.ValueChanged += delegate { onChange(); };
            Controls.Add(n);
            return n;
        }

        string T(string en, string ru, string es) { return lang == 1 ? ru : lang == 2 ? es : en; }

        void LayoutForm()
        {
            int m = Theme.D(12), row = Theme.D(26), gap = Theme.D(6);
            int leftW = Theme.D(240);
            int y = m;

            // top strip
            enableToggle.SetBounds(m, y + (row - Theme.D(18)) / 2, Theme.D(34), Theme.D(18));
            Label en = EnsureLabel("en", T("Enabled", "Включено", "Activado"));
            en.SetBounds(enableToggle.Right + Theme.D(6), y, Theme.D(90), row);
            Label pr = EnsureLabel("pr", T("Preset", "Пресет", "Preajuste"));
            pr.SetBounds(en.Right + Theme.D(12), y, Theme.D(55), row);
            presetDd.SetBounds(pr.Right + Theme.D(4), y, Theme.D(200), row);
            savePresetBtn.SetBounds(presetDd.Right + Theme.D(6), y, Theme.D(72), row);
            delPresetBtn.SetBounds(savePresetBtn.Right + Theme.D(4), y, Theme.D(72), row);
            y += row + gap;

            modeTabs.SetBounds(m, y, Theme.D(220), row);
            y += row + gap;

            // tool row: snap / locks
            int tx = m;
            PlaceTool(snapToggle, T("Snap", "Привязка", "Ajuste"), ref tx, y, row);
            PlaceTool(lockAspectToggle, T("Aspect", "Пропорции", "Proporción"), ref tx, y, row);
            PlaceTool(preventMoveToggle, T("Lock move", "Блок. движ.", "Bloq. mov."), ref tx, y, row);
            PlaceTool(preventScaleToggle, T("Lock scale", "Блок. масшт.", "Bloq. escala"), ref tx, y, row);
            PlaceTool(scaleCenterToggle, T("Scale center", "Масшт. от центра", "Escala centro"), ref tx, y, row);
            y += row + gap;
            tx = m;
            PlaceTool(gridMoveToggle, T("Grid movement", "Движение по сетке", "Mover en cuadrícula"), ref tx, y, row);
            PlaceTool(rotationToggle, T("Rotation", "Вращение", "Rotación"), ref tx, y, row);
            y += row + gap;
            Label gs = EnsureLabel("gridsp", T("Grid spacing", "Шаг сетки", "Espaciado"));
            gs.SetBounds(m, y, Theme.D(100), row);
            gridBox.SetBounds(m + Theme.D(104), y, Theme.D(60), row);
            Label rs = EnsureLabel("rotsnap", T("Rot. snap °", "Привяз. °", "Ajuste °"));
            rs.SetBounds(gridBox.Right + Theme.D(12), y, Theme.D(90), row);
            rotSnapBox.SetBounds(rs.Right + Theme.D(4), y, Theme.D(50), row);
            y += row + gap;

            Label lg = EnsureLabel("layoutgrid", T("Layout grid", "Сетка", "Cuadrícula"));
            lg.SetBounds(m, y, Theme.D(90), row);
            layoutGridDd.SetBounds(lg.Right + Theme.D(4), y, Theme.D(110), row);
            Label cx = EnsureLabel("gcols", "C");
            cx.SetBounds(layoutGridDd.Right + Theme.D(6), y, Theme.D(14), row);
            gridColsBox.SetBounds(cx.Right, y, Theme.D(44), row);
            Label rx = EnsureLabel("grows", "R");
            rx.SetBounds(gridColsBox.Right + Theme.D(4), y, Theme.D(14), row);
            gridRowsBox.SetBounds(rx.Right, y, Theme.D(44), row);
            y += row + gap;
            fitGridBtn.SetBounds(m, y, Theme.D(100), row);
            snapGridBtn.SetBounds(fitGridBtn.Right + Theme.D(6), y, Theme.D(110), row);
            y += row + gap;

            int panelTop = y;
            int fieldY = panelTop;
            bool pos = true;

            // show/hide groups
            SetVis(pos, xBox, yBox, wBox, hBox, angBox, rotBox, offXBox, offYBox);
            SetVis(false, shadowToggle, shX, shY, shBlur, shAlpha, shW, shH);

            if (pos)
            {
                fieldY = Field(T("Position", "Позиция", "Posición"), null, m, fieldY, row, true);
                fieldY = Field("X", xBox, m, fieldY, row, false);
                fieldY = Field("Y", yBox, m, fieldY, row, false);
                fieldY = Field(T("Width", "Ширина", "Ancho"), wBox, m, fieldY, row, false);
                fieldY = Field(T("Height", "Высота", "Alto"), hBox, m, fieldY, row, false);
                fieldY += gap;
                fieldY = Field(T("Orientation", "Ориентация", "Orientación"), null, m, fieldY, row, true);
                fieldY = Field(T("Angle °", "Угол °", "Ángulo °"), angBox, m, fieldY, row, false);
                fieldY += gap;
                fieldY = Field(T("Rotation", "Вращение", "Rotación"), null, m, fieldY, row, true);
                fieldY = Field(T("Angle °", "Угол °", "Ángulo °"), rotBox, m, fieldY, row, false);
                fieldY = Field("X Offset", offXBox, m, fieldY, row, false);
                fieldY = Field("Y Offset", offYBox, m, fieldY, row, false);
            }

            int by = ClientSize.Height - Theme.D(48);
            workspace.SetBounds(leftW + m, panelTop, ClientSize.Width - leftW - m * 2, by - panelTop - Theme.D(8));

            okBtn.SetBounds(ClientSize.Width - m - Theme.D(110), by, Theme.D(110), Theme.D(32));
            cancelBtn.SetBounds(okBtn.Left - Theme.D(8) - Theme.D(100), by, Theme.D(100), Theme.D(32));
            resetBtn.SetBounds(m, by, Theme.D(100), Theme.D(32));
        }

        void SetVis(bool vis, params Control[] cs)
        {
            foreach (Control c in cs) if (c != null) c.Visible = vis;
        }

        void PlaceTool(Toggle t, string label, ref int x, int y, int row)
        {
            t.SetBounds(x, y + (row - Theme.D(18)) / 2, Theme.D(34), Theme.D(18));
            Label l = EnsureLabel("tool_" + label, label);
            l.SetBounds(t.Right + Theme.D(4), y, Theme.D(88), row);
            x = l.Right + Theme.D(10);
        }

        int Field(string label, NumBox box, int x, int y, int row, bool header)
        {
            Label l = EnsureLabel("f_" + label + (box != null ? box.GetHashCode().ToString() : "h"), label);
            l.ForeColor = header ? Theme.Text : Theme.Dim;
            l.Font = header ? Theme.Semi : Theme.Base;
            if (box == null)
            {
                l.SetBounds(x, y, Theme.D(220), row);
                return y + row + Theme.D(2);
            }
            l.SetBounds(x, y, Theme.D(100), row);
            box.SetBounds(x + Theme.D(104), y, Theme.D(110), row);
            box.Visible = true;
            return y + row + Theme.D(4);
        }

        Label EnsureLabel(string key, string text)
        {
            foreach (Control c in Controls)
            {
                if (c is Label && object.Equals(c.Tag, key))
                {
                    c.Text = text;
                    c.Visible = true;
                    return (Label)c;
                }
            }
            Label l = new Label();
            l.Tag = key;
            l.Text = text;
            l.AutoSize = false;
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.ForeColor = Theme.Dim;
            Controls.Add(l);
            return l;
        }

        void SyncBoxes()
        {
            xBox.Value = work.X; yBox.Value = work.Y;
            wBox.Value = work.Width; hBox.Value = work.Height;
            angBox.Value = work.Angle; rotBox.Value = work.RotZ;
            offXBox.Value = work.RotOffX; offYBox.Value = work.RotOffY;
            shadowToggle.Checked = work.Shadow;
            shX.Value = work.ShadowX; shY.Value = work.ShadowY;
            shW.Value = work.ShadowWidth; shH.Value = work.ShadowHeight;
            shBlur.Value = work.ShadowBlur; shAlpha.Value = work.ShadowAlpha;
            enableToggle.Checked = work.Enabled;
            workspace.Invalidate();
        }

        void ResetFull()
        {
            work.Enabled = true;
            work.X = 0; work.Y = 0;
            work.Width = frameW; work.Height = frameH;
            work.Angle = work.RotZ = work.RotOffX = work.RotOffY = 0;
            work.Shadow = false;
            work.ShadowX = 8; work.ShadowY = -8; work.ShadowBlur = 12; work.ShadowAlpha = 50;
            work.ShadowWidth = work.Width; work.ShadowHeight = work.Height; work.RotationEnabled = true; rotationOn = true; rotationToggle.Checked = true;
            SyncBoxes();
        }

        void LoadPresetList()
        {
            presetNames.Clear();
            presetNames.Add(T("(Default)", "(По умолчанию)", "(Predeterminado)"));
            try
            {
                Directory.CreateDirectory(PresetDir);
                foreach (string f in Directory.GetFiles(PresetDir, "*.tm.txt"))
                    presetNames.Add(Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(f)));
            }
            catch { }
        }

        void LoadPreset(string name)
        {
            if (string.IsNullOrEmpty(name) || name.StartsWith("(")) { ResetFull(); return; }
            try
            {
                string path = Path.Combine(PresetDir, name + ".tm.txt");
                if (!File.Exists(path)) return;
                TrackMotionSpec t = TrackMotionSpec.Parse(File.ReadAllText(path, Encoding.UTF8).Trim());
                work.Enabled = t.Enabled;
                work.X = t.X; work.Y = t.Y; work.Width = t.Width; work.Height = t.Height;
                work.Angle = t.Angle; work.RotZ = t.RotZ; work.RotOffX = t.RotOffX; work.RotOffY = t.RotOffY;
                work.Shadow = false; // legacy preset shadow data is intentionally ignored
                work.RotationEnabled = t.RotationEnabled; rotationOn = t.RotationEnabled; rotationToggle.Checked = t.RotationEnabled; angBox.Enabled = rotBox.Enabled = offXBox.Enabled = offYBox.Enabled = t.RotationEnabled;
                work.ShadowBlur = t.ShadowBlur; work.ShadowAlpha = t.ShadowAlpha;
                work.Preset = name;
                SyncBoxes();
            }
            catch (Exception ex) { Ui.Warn(this, ex.Message); }
        }

        void SavePreset()
        {
            string name = InputDialog.Ask(this, T("Save preset", "Сохранить пресет", "Guardar preajuste"),
                T("Preset name", "Имя пресета", "Nombre"), work.Preset ?? "");
            if (string.IsNullOrEmpty(name)) return;
            try
            {
                Directory.CreateDirectory(PresetDir);
                work.Preset = name;
                File.WriteAllText(Path.Combine(PresetDir, name + ".tm.txt"), work.Serialize(), Encoding.UTF8);
                LoadPresetList();
                presetDd.Items.Clear();
                presetDd.Items.AddRange(presetNames);
                int ix = presetNames.IndexOf(name);
                presetDd.SetValueSilently(ix >= 0 ? ix : 0);
                presetDd.Invalidate();
            }
            catch (Exception ex) { Ui.Warn(this, ex.Message); }
        }

        void DeletePreset()
        {
            if (presetDd.Value <= 0) return;
            string name = presetNames[presetDd.Value];
            if (!Ui.Confirm(this, T("Delete preset?", "Удалить пресет?", "¿Eliminar preajuste?") + "\n" + name)) return;
            try
            {
                string path = Path.Combine(PresetDir, name + ".tm.txt");
                if (File.Exists(path)) File.Delete(path);
                LoadPresetList();
                presetDd.Items.Clear();
                presetDd.Items.AddRange(presetNames);
                presetDd.SetValueSilently(0);
                presetDd.Invalidate();
            }
            catch (Exception ex) { Ui.Warn(this, ex.Message); }
        }

        /// <summary>Center-gizmo workspace like VEGAS Track Motion (drag center to move, not corner handles).</summary>

        void ApplyLayoutGridPreset()
        {
            if (layoutGridDd == null || layoutGridDd.Value < 0) return;
            string s = layoutGridDd.Items[layoutGridDd.Value];
            if (s == null) return;
            if (s.IndexOf("Custom", StringComparison.OrdinalIgnoreCase) >= 0
                || s.IndexOf("Своя", StringComparison.OrdinalIgnoreCase) >= 0
                || s.IndexOf("Personalizada", StringComparison.OrdinalIgnoreCase) >= 0)
                return; // keep current cols/rows
            string[] parts = s.Split(new char[] { '×', 'x', 'X' });
            int c, r;
            if (parts.Length == 2
                && int.TryParse(parts[0].Trim(), out c)
                && int.TryParse(parts[1].Trim(), out r)
                && c >= 1 && r >= 1)
            {
                work.GridCols = c;
                work.GridRows = r;
                if (gridColsBox != null) gridColsBox.Value = c;
                if (gridRowsBox != null) gridRowsBox.Value = r;
                if (workspace != null) workspace.Invalidate();
            }
        }

        /// <summary>Resize & center the box into the nearest layout-grid cell.</summary>
        void FitToNearestCell()
        {
            int cols = Math.Max(1, work.GridCols);
            int rows = Math.Max(1, work.GridRows);
            double cellW = frameW / (double)cols;
            double cellH = frameH / (double)rows;
            // current center in frame coords (0,0 = frame center)
            double cx = frameW / 2.0 + work.X;
            double cy = frameH / 2.0 - work.Y;
            int col = (int)Math.Floor(cx / cellW);
            int row = (int)Math.Floor(cy / cellH);
            if (col < 0) col = 0; if (col >= cols) col = cols - 1;
            if (row < 0) row = 0; if (row >= rows) row = rows - 1;
            double left = col * cellW;
            double top = row * cellH;
            work.Width = cellW;
            work.Height = cellH;
            // PositionX/Y = offset of media center from frame center
            work.X = (left + cellW / 2.0) - frameW / 2.0;
            work.Y = frameH / 2.0 - (top + cellH / 2.0);
            SyncBoxes();
        }

        /// <summary>Snap position and size to layout grid lines without changing cell choice.</summary>
        void SnapBoxToGrid()
        {
            int cols = Math.Max(1, work.GridCols);
            int rows = Math.Max(1, work.GridRows);
            double cellW = frameW / (double)cols;
            double cellH = frameH / (double)rows;
            // size
            work.Width = Math.Max(cellW, Math.Round(work.Width / cellW) * cellW);
            work.Height = Math.Max(cellH, Math.Round(work.Height / cellH) * cellH);
            // center
            double cx = frameW / 2.0 + work.X;
            double cy = frameH / 2.0 - work.Y;
            cx = Math.Round(cx / cellW) * cellW + (work.Width / 2.0) % cellW;
            // better: snap top-left then recompute center
            double left = cx - work.Width / 2.0;
            double top = cy - work.Height / 2.0;
            left = Math.Round(left / cellW) * cellW;
            top = Math.Round(top / cellH) * cellH;
            work.X = (left + work.Width / 2.0) - frameW / 2.0;
            work.Y = frameH / 2.0 - (top + work.Height / 2.0);
            SyncBoxes();
        }

        /// <summary>VEGAS-like workspace: center gizmo, drag-to-move, outside drag = orientation, shadow offset.</summary>
        internal sealed class WorkspaceView : Control
        {
            readonly TrackMotionForm host;
            enum DragKind { None, Move, Rotate, Scale, ShadowMove }
            DragKind drag;
            Point last, startMouse;
            double startAngle, startOrient, startW, startH, startX, startY;
            double viewZoom = 1;
            Point viewPan = Point.Empty;

            public WorkspaceView(TrackMotionForm host)
            {
                this.host = host;
                DoubleBuffered = true;
                BackColor = Theme.Input;
                Cursor = Cursors.Cross;
            }

            Rectangle FrameRect()
            {
                int fw = host.frameW, fh = host.frameH;
                Rectangle area = ClientRectangle;
                area.Inflate(-Theme.D(16), -Theme.D(16));
                double scale = Math.Min(area.Width / (double)fw, area.Height / (double)fh) * viewZoom;
                int dw = (int)Math.Round(fw * scale), dh = (int)Math.Round(fh * scale);
                int ox = area.X + (area.Width - dw) / 2 + viewPan.X;
                int oy = area.Y + (area.Height - dh) / 2 + viewPan.Y;
                return new Rectangle(ox, oy, Math.Max(8, dw), Math.Max(8, dh));
            }

            double ScaleFactor()
            {
                Rectangle f = FrameRect();
                return f.Width / (double)host.frameW;
            }

            PointF MediaCenterScreen()
            {
                TrackMotionSpec w = host.work;
                Rectangle f = FrameRect();
                double s = ScaleFactor();
                double cx = host.frameW / 2.0 + w.X;
                double cy = host.frameH / 2.0 - w.Y;
                return new PointF((float)(f.X + cx * s), (float)(f.Y + cy * s));
            }

            Rectangle MediaRect()
            {
                TrackMotionSpec w = host.work;
                Rectangle f = FrameRect();
                double s = ScaleFactor();
                double cx = host.frameW / 2.0 + w.X;
                double cy = host.frameH / 2.0 - w.Y;
                double mw = Math.Max(1, w.Width), mh = Math.Max(1, w.Height);
                return new Rectangle(
                    f.X + (int)Math.Round((cx - mw / 2) * s),
                    f.Y + (int)Math.Round((cy - mh / 2) * s),
                    Math.Max(4, (int)Math.Round(mw * s)),
                    Math.Max(4, (int)Math.Round(mh * s)));
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.Clear(Theme.Input);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                TrackMotionSpec w = host.work;
                Rectangle frame = FrameRect();
                double s = ScaleFactor();

                // VEGAS-style dotted grid (points, not lines)
                using (SolidBrush dot = new SolidBrush(Color.FromArgb(90, Theme.Dim)))
                {
                    double step = Math.Max(4, host.gridSpacing) * s;
                    if (step >= 3)
                    {
                        for (double x = frame.Left; x <= frame.Right + 0.5; x += step)
                            for (double y = frame.Top; y <= frame.Bottom + 0.5; y += step)
                                g.FillRectangle(dot, (float)x, (float)y, 1.5f, 1.5f);
                    }
                }
                using (Pen border = new Pen(Theme.Border)) g.DrawRectangle(border, frame);

                // Layout grid N×M (cell divisions)
                int cols = Math.Max(1, host.work.GridCols);
                int rows = Math.Max(1, host.work.GridRows);
                if (cols > 1 || rows > 1)
                {
                    using (Pen cellPen = new Pen(Color.FromArgb(70, Theme.Accent)))
                    {
                        for (int c = 1; c < cols; c++)
                        {
                            float x = frame.Left + (float)(frame.Width * (c / (double)cols));
                            g.DrawLine(cellPen, x, frame.Top, x, frame.Bottom);
                        }
                        for (int r = 1; r < rows; r++)
                        {
                            float y = frame.Top + (float)(frame.Height * (r / (double)rows));
                            g.DrawLine(cellPen, frame.Left, y, frame.Right, y);
                        }
                    }
                }

                Rectangle media = MediaRect();

                // shadow rect (offset)
                if (w.Shadow && host.mode == 1) // No UI path can enable this legacy-only mode.
                {
                    int shWpx = Math.Max(4, (int)Math.Round((w.ShadowWidth > 1 ? w.ShadowWidth : w.Width) * s));
                    int shHpx = Math.Max(4, (int)Math.Round((w.ShadowHeight > 1 ? w.ShadowHeight : w.Height) * s));
                    Rectangle sh = new Rectangle(media.Left + (media.Width - shWpx) / 2,
                        media.Top + (media.Height - shHpx) / 2, shWpx, shHpx);
                    sh.Offset((int)Math.Round(w.ShadowX * s), (int)Math.Round(-w.ShadowY * s));
                    GraphicsState shadowState = g.Save();
                    if (host.rotationOn)
                    {
                        PointF shadowCenter = new PointF(sh.Left + sh.Width / 2f, sh.Top + sh.Height / 2f);
                        g.TranslateTransform(shadowCenter.X, shadowCenter.Y);
                        g.RotateTransform((float)(-w.Angle));
                        g.TranslateTransform(-shadowCenter.X, -shadowCenter.Y);
                    }
                    using (SolidBrush b = new SolidBrush(Color.FromArgb((int)Math.Max(25, w.ShadowAlpha * 2.2), 0, 0, 0)))
                        g.FillRectangle(b, sh);
                    using (Pen p = new Pen(Color.FromArgb(160, Theme.Dim), 1f)) g.DrawRectangle(p, sh);
                    g.Restore(shadowState);
                    if (host.mode == 1)
                    {
                        int sgx = sh.X + sh.Width / 2, sgy = sh.Y + sh.Height / 2;
                        using (Pen ax = new Pen(Theme.Dim, 1.2f))
                        {
                            g.DrawLine(ax, sgx - Theme.D(20), sgy, sgx + Theme.D(20), sgy);
                            g.DrawLine(ax, sgx, sgy - Theme.D(20), sgx, sgy + Theme.D(20));
                        }
                    }
                }

                // main media (rotated for preview)
                GraphicsState st = g.Save();
                PointF center = MediaCenterScreen();
                g.TranslateTransform(center.X, center.Y);
                g.RotateTransform((float)(host.rotationOn ? -w.Angle : 0)); // screen vs Vegas orientation
                g.TranslateTransform(-center.X, -center.Y);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(w.Enabled ? 110 : 40, Theme.Accent)))
                    g.FillRectangle(b, media);
                using (Pen p = new Pen(Theme.Accent, 1.5f)) g.DrawRectangle(p, media);
                g.Restore(st);

                // Visible corner resize handles for the active editing layer.
                Rectangle handleRect = media;
                if (host.mode == 1)
                {
                    int hw = Math.Max(4, (int)Math.Round(w.ShadowWidth * s));
                    int hh = Math.Max(4, (int)Math.Round(w.ShadowHeight * s));
                    handleRect = new Rectangle(media.Left + (media.Width - hw) / 2,
                        media.Top + (media.Height - hh) / 2, hw, hh);
                    handleRect.Offset((int)Math.Round(w.ShadowX * s), (int)Math.Round(-w.ShadowY * s));
                }
                int hs = Theme.D(9);
                Point[] handlePoints = {
                    new Point(handleRect.Left, handleRect.Top),
                    new Point(handleRect.Right, handleRect.Top),
                    new Point(handleRect.Left, handleRect.Bottom),
                    new Point(handleRect.Right, handleRect.Bottom)
                };
                using (SolidBrush hb = new SolidBrush(Theme.Input))
                using (Pen hp = new Pen(Theme.Accent, 1.5f))
                {
                    foreach (Point hpnt in handlePoints)
                    {
                        Rectangle hr = new Rectangle(hpnt.X - hs / 2, hpnt.Y - hs / 2, hs, hs);
                        g.FillRectangle(hb, hr);
                        g.DrawRectangle(hp, hr);
                    }
                }

                // orientation ring when rotating or non-zero angle
                if (host.rotationOn && (drag == DragKind.Rotate || Math.Abs(w.Angle) > 0.05))
                {
                    float rad = (float)(Math.Max(media.Width, media.Height) * 0.55);
                    using (Pen ring = new Pen(Color.FromArgb(120, Theme.Accent), 1f))
                        g.DrawEllipse(ring, center.X - rad, center.Y - rad, rad * 2, rad * 2);
                }

                // center gizmo
                int gx = (int)Math.Round(center.X), gy = (int)Math.Round(center.Y);
                int arm = Theme.D(40);
                using (Pen ax = new Pen(Theme.Text, 1.5f))
                {
                    g.DrawLine(ax, gx - arm, gy, gx + arm, gy);
                    g.DrawLine(ax, gx, gy - arm, gx, gy + arm);
                }
                using (SolidBrush b = new SolidBrush(Theme.Accent))
                    g.FillEllipse(b, gx - Theme.D(4), gy - Theme.D(4), Theme.D(8), Theme.D(8));
                TextRenderer.DrawText(g, "X", Theme.Small, new Point(gx + arm + 2, gy - Theme.D(8)), Theme.Text, TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, "Y", Theme.Small, new Point(gx + 4, gy - arm - Theme.D(14)), Theme.Text, TextFormatFlags.NoPrefix);

                string tip = host.mode == 1
                    ? host.T("Drag shadow offset · enable 2D Shadow", "Тяните смещение тени · включите 2D Тень", "Arrastra el desplazamiento de sombra")
                    : host.T("Drag center to move · outside = rotate · corners = scale",
                        "Центр — двигать · снаружи — поворот · углы — масштаб",
                        "Centro = mover · fuera = rotar · esquinas = escala");
                TextRenderer.DrawText(g, tip, Theme.Small, new Rectangle(0, Height - Theme.D(22), Width, Theme.D(20)), Theme.Faint,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) { base.OnMouseDown(e); return; }
                TrackMotionSpec w = host.work;
                PointF c = MediaCenterScreen();
                Rectangle media = MediaRect();
                double dist = Math.Sqrt((e.X - c.X) * (e.X - c.X) + (e.Y - c.Y) * (e.Y - c.Y));
                double diag = Math.Sqrt(media.Width * media.Width + media.Height * media.Height) * 0.5;

                if (host.mode == 1)
                {
                    int shWpx = Math.Max(4, (int)Math.Round(w.ShadowWidth * ScaleFactor()));
                    int shHpx = Math.Max(4, (int)Math.Round(w.ShadowHeight * ScaleFactor()));
                    Rectangle shadowHitRect = new Rectangle(media.Left + (media.Width - shWpx) / 2,
                        media.Top + (media.Height - shHpx) / 2, shWpx, shHpx);
                    shadowHitRect.Offset((int)Math.Round(w.ShadowX * ScaleFactor()), (int)Math.Round(-w.ShadowY * ScaleFactor()));
                    if (NearCorner(e.Location, shadowHitRect) && !host.preventScale)
                    {
                        drag = DragKind.Scale;
                        startW = w.ShadowWidth; startH = w.ShadowHeight;
                        startX = w.X; startY = w.Y;
                    }
                    else
                    {
                        drag = DragKind.ShadowMove;
                    }
                }
                else if (host.rotationOn && dist > diag * 1.05 && dist < diag * 1.8)
                {
                    drag = DragKind.Rotate;
                    startAngle = Math.Atan2(e.Y - c.Y, e.X - c.X) * 180 / Math.PI;
                    startOrient = w.Angle;
                }
                else if (NearCorner(e.Location, media) && !host.preventScale)
                {
                    drag = DragKind.Scale;
                    startW = w.Width; startH = w.Height;
                    startX = w.X; startY = w.Y;
                }
                else if (!host.preventMove)
                {
                    drag = DragKind.Move;
                }
                else drag = DragKind.None;

                last = e.Location;
                startMouse = e.Location;
                Capture = true;
                base.OnMouseDown(e);
            }

            bool NearCorner(Point p, Rectangle r)
            {
                int pad = Theme.D(14);
                // corners
                Point[] corners = {
                    new Point(r.Left, r.Top), new Point(r.Right, r.Top),
                    new Point(r.Left, r.Bottom), new Point(r.Right, r.Bottom)
                };
                foreach (Point c in corners)
                    if (Math.Abs(p.X - c.X) <= pad && Math.Abs(p.Y - c.Y) <= pad) return true;
                // edges (midpoints) — scale like VEGAS selection box
                Point[] mids = {
                    new Point(r.Left + r.Width / 2, r.Top),
                    new Point(r.Left + r.Width / 2, r.Bottom),
                    new Point(r.Left, r.Top + r.Height / 2),
                    new Point(r.Right, r.Top + r.Height / 2)
                };
                foreach (Point c in mids)
                    if (Math.Abs(p.X - c.X) <= pad && Math.Abs(p.Y - c.Y) <= pad) return true;
                // near any border
                bool onBorder =
                    (p.X >= r.Left - pad && p.X <= r.Right + pad && Math.Abs(p.Y - r.Top) <= pad) ||
                    (p.X >= r.Left - pad && p.X <= r.Right + pad && Math.Abs(p.Y - r.Bottom) <= pad) ||
                    (p.Y >= r.Top - pad && p.Y <= r.Bottom + pad && Math.Abs(p.X - r.Left) <= pad) ||
                    (p.Y >= r.Top - pad && p.Y <= r.Bottom + pad && Math.Abs(p.X - r.Right) <= pad);
                return onBorder;
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                drag = DragKind.None; Capture = false;
                base.OnMouseUp(e);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                if (drag == DragKind.None)
                {
                    Rectangle hit = MediaRect();
                    if (host.mode == 1)
                    {
                        int shWpx = Math.Max(4, (int)Math.Round(host.work.ShadowWidth * ScaleFactor()));
                        int shHpx = Math.Max(4, (int)Math.Round(host.work.ShadowHeight * ScaleFactor()));
                        hit = new Rectangle(hit.Left + (hit.Width - shWpx) / 2,
                            hit.Top + (hit.Height - shHpx) / 2, shWpx, shHpx);
                        hit.Offset((int)Math.Round(host.work.ShadowX * ScaleFactor()), (int)Math.Round(-host.work.ShadowY * ScaleFactor()));
                    }
                    Cursor = NearCorner(e.Location, hit) ? Cursors.SizeNWSE
                        : (host.mode == 1 ? Cursors.SizeAll : Cursors.Cross);
                    base.OnMouseMove(e);
                    return;
                }
                TrackMotionSpec w = host.work;
                double s = ScaleFactor();
                if (s < 1e-6) return;
                double dx = (e.X - last.X) / s;
                double dy = (e.Y - last.Y) / s;

                if (drag == DragKind.Move)
                {
                    w.X += dx;
                    w.Y -= dy;
                    if (host.gridMoveOn) { w.X = SnapGridX(w.X); w.Y = SnapGridY(w.Y); } else if (host.snapOn) { w.X = Snap(w.X); w.Y = Snap(w.Y); }
                    host.xBox.Value = w.X; host.yBox.Value = w.Y;
                }
                else if (drag == DragKind.ShadowMove)
                {
                    w.ShadowX += dx;
                    w.ShadowY -= dy;
                    if (host.snapOn) { w.ShadowX = Snap(w.ShadowX); w.ShadowY = Snap(w.ShadowY); }
                    w.Shadow = true;
                    host.shadowToggle.Checked = true;
                    host.shX.Value = w.ShadowX; host.shY.Value = w.ShadowY;
                }
                else if (drag == DragKind.Rotate && host.rotationOn)
                {
                    PointF c = MediaCenterScreen();
                    double ang = Math.Atan2(e.Y - c.Y, e.X - c.X) * 180 / Math.PI;
                    double delta = ang - startAngle;
                    w.Angle = startOrient - delta;
                    if (host.snapOn && host.rotSnap > 0)
                        w.Angle = Math.Round(w.Angle / host.rotSnap) * host.rotSnap;
                    host.angBox.Value = w.Angle;
                }
                else if (drag == DragKind.Scale)
                {
                    // Scale relative to start distance from center (VEGAS Scale About Center)
                    PointF c = MediaCenterScreen();
                    if (host.mode == 1)
                    {
                        c.X += (float)(w.ShadowX * s);
                        c.Y -= (float)(w.ShadowY * s);
                    }
                    double dist0 = Math.Max(8, Math.Sqrt((startMouse.X - c.X) * (startMouse.X - c.X) + (startMouse.Y - c.Y) * (startMouse.Y - c.Y)));
                    double dist1 = Math.Max(8, Math.Sqrt((e.X - c.X) * (e.X - c.X) + (e.Y - c.Y) * (e.Y - c.Y)));
                    double k = dist1 / dist0;
                    double nw = Math.Max(8, startW * k);
                    double nh = Math.Max(8, startH * k);
                    if (host.lockAspect)
                    {
                        double ar = startW / Math.Max(1, startH);
                        // keep aspect from the larger relative change
                        nh = nw / ar;
                    }
                    if (host.snapOn)
                    {
                        nw = Math.Max(8, Snap(nw));
                        nh = host.lockAspect ? nw * (startH / Math.Max(1, startW)) : Math.Max(8, Snap(nh));
                    }
                    if (host.mode == 1)
                    {
                        w.ShadowWidth = nw; w.ShadowHeight = nh;
                        host.shW.Value = w.ShadowWidth; host.shH.Value = w.ShadowHeight;
                    }
                    else
                    {
                        w.Width = nw; w.Height = nh;
                        host.wBox.Value = w.Width; host.hBox.Value = w.Height;
                    }
                    // Scaling is centered, matching Track Motion's Scale About Center behavior.
                }

                last = e.Location;
                Invalidate();
                base.OnMouseMove(e);
            }

            double Snap(double v)
            {
                double g = Math.Max(1, host.gridSpacing);
                return Math.Round(v / g) * g;
            }

            double SnapGridX(double v)
            {
                double cell = host.frameW / (double)Math.Max(1, host.work.GridCols);
                return Math.Round(v / cell) * cell;
            }
            double SnapGridY(double v)
            {
                double cell = host.frameH / (double)Math.Max(1, host.work.GridRows);
                return Math.Round(v / cell) * cell;
            }

            protected override void OnMouseWheel(MouseEventArgs e)
            {
                // workspace zoom
                viewZoom = Math.Max(0.25, Math.Min(4.0, viewZoom * (e.Delta > 0 ? 1.1 : 0.9)));
                Invalidate();
                base.OnMouseWheel(e);
            }
        }

    }

    // =========================================================================================
    //  Small windows
    // =========================================================================================

    internal sealed class ProgressWindow : Form
    {
        readonly int total;
        int done, lastPaint;
        bool cancelled;
        readonly Btn stopBtn;

        public bool Cancelled { get { return cancelled; } }

        public ProgressWindow(int total)
        {
            this.total = Math.Max(1, total);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Theme.Card;
            Font = Theme.Base;
            DoubleBuffered = true;
            ClientSize = new Size(Theme.D(400), Theme.D(128));
            stopBtn = new Btn("Stop", BtnKind.Secondary);
            stopBtn.SetBounds(ClientSize.Width - Theme.D(16) - Theme.D(84), ClientSize.Height - Theme.D(16) - Theme.D(32), Theme.D(84), Theme.D(32));
            stopBtn.Click += delegate { cancelled = true; stopBtn.Enabled = false; stopBtn.Text = "Stopping\u2026"; };
            Controls.Add(stopBtn);
        }

        /// <summary>Counts one clip; returns true when the user pressed Stop.</summary>
        public bool Step()
        {
            done++;
            int now = Environment.TickCount;
            if (unchecked(now - lastPaint) > 50 || done >= total)
            {
                lastPaint = now;
                Invalidate();
                Application.DoEvents();
            }
            return cancelled;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int pad = Theme.D(18);
            using (Pen p = new Pen(Theme.InputBorder)) g.DrawRectangle(p, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            TextRenderer.DrawText(g, cancelled ? "Stopping\u2026" : "Placing clips\u2026", Theme.Semi, new Point(pad, pad), Theme.Text, TextFormatFlags.NoPrefix);
            string count = Math.Min(done, total) + " of " + total;
            Size cs = TextRenderer.MeasureText(count, Theme.Base);
            TextRenderer.DrawText(g, count, Theme.Base, new Point(ClientSize.Width - pad - cs.Width, pad), Theme.Dim, TextFormatFlags.NoPrefix);
            Rectangle bar = new Rectangle(pad, Theme.D(50), ClientSize.Width - pad * 2, Theme.D(8));
            Theme.FillRound(g, bar, Theme.D(4), Theme.Input, Theme.Input);
            int w = (int)Math.Round(bar.Width * Math.Min(1.0, done / (double)total));
            if (w > Theme.D(8)) Theme.FillRound(g, new Rectangle(bar.X, bar.Y, w, bar.Height), Theme.D(4), Theme.Accent, Theme.Accent);
            TextRenderer.DrawText(g, "One Ctrl+Z undoes the whole run.", Theme.Small, new Point(pad, ClientSize.Height - Theme.D(16) - Theme.D(24)), Theme.Faint, TextFormatFlags.NoPrefix);
        }
    }

    internal sealed class InputDialog : Form
    {
        readonly Field box;

        InputDialog(string title, string prompt, string initial)
        {
            Text = title;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Card;
            ForeColor = Theme.Text;
            Font = Theme.Base;
            ClientSize = new Size(Theme.D(360), Theme.D(142));
            Label l = new Label();
            l.AutoSize = false;
            l.Text = prompt;
            l.ForeColor = Theme.Dim;
            l.SetBounds(Theme.D(18), Theme.D(14), Theme.D(320), Theme.D(22));
            Controls.Add(l);
            box = new Field();
            box.Text = initial;
            box.SetBounds(Theme.D(18), Theme.D(40), Theme.D(324), Theme.D(32));
            Controls.Add(box);
            Btn ok = new Btn("Save", BtnKind.Primary);
            ok.DialogResult = DialogResult.OK;
            ok.SetBounds(Theme.D(342) - Theme.D(96), Theme.D(92), Theme.D(96), Theme.D(34));
            Controls.Add(ok);
            Btn cancel = new Btn("Cancel", BtnKind.Secondary);
            cancel.DialogResult = DialogResult.Cancel;
            cancel.SetBounds(ok.Left - Theme.D(8) - Theme.D(90), ok.Top, Theme.D(90), Theme.D(34));
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Native.DarkTitleBar(Handle); }
        protected override void OnShown(EventArgs e) { base.OnShown(e); box.FocusAndSelectAll(); }

        public static string Ask(IWin32Window owner, string title, string prompt, string initial)
        {
            using (InputDialog d = new InputDialog(title, prompt, initial))
                return d.ShowDialog(owner) == DialogResult.OK ? d.box.Text : null;
        }
    }

    // =========================================================================================
    //  Theme + controls (all hand-painted so the whole window stays dark)
    // =========================================================================================

    internal static class Theme
    {
        public static float S = 1f;
        // Black and white, with VEGAS's blue-grey as the only tint.
        public static Color Bg = Rgb(0x111214), Card = Rgb(0x18191C), Row = Rgb(0x202226), Border = Rgb(0x26282C),
            Input = Rgb(0x1E2023), InputHover = Rgb(0x272A2E), InputBorder = Rgb(0x32353A), Raised = Rgb(0x3A3E44),
            Text = Rgb(0xF1F2F4), Dim = Rgb(0xA2A7AE), Faint = Rgb(0x6B7078),
            Accent = Rgb(0x8EA3B9), AccentHover = Rgb(0xA3B5C8), AccentDown = Rgb(0x7A8FA5), AccentSoft = Rgb(0x232A32),
            Primary = Rgb(0xECEEF1), PrimaryHover = Rgb(0xFFFFFF), PrimaryDown = Rgb(0xD0D4D9),
            Danger = Rgb(0xE07A72);
        public static string CurrentName = "Light";
        public static void Set(string name)
        {
            CurrentName = String.IsNullOrEmpty(name) ? "Light" : name;
            if (String.Equals(CurrentName, "Dark", StringComparison.OrdinalIgnoreCase))
            {
                Bg=Rgb(0x17191C); Card=Rgb(0x22252A); Row=Rgb(0x2C3036); Border=Rgb(0x3A3F46); Input=Rgb(0x191C20); InputHover=Rgb(0x30353C); InputBorder=Rgb(0x454B54); Raised=Rgb(0x555D67); Text=Rgb(0xF4F1E8); Dim=Rgb(0xB7B5AE); Faint=Rgb(0x858A90); Accent=Rgb(0xE5B64D); AccentHover=Rgb(0xF2C96A); AccentDown=Rgb(0xC9972F); AccentSoft=Rgb(0x40351F); Primary=Rgb(0xF1EBDD); PrimaryHover=Rgb(0xFFFFFF); PrimaryDown=Rgb(0xD8D0C0); Danger=Rgb(0xE47B70);
            }
            else if (String.Equals(CurrentName, "Sunset", StringComparison.OrdinalIgnoreCase))
            {
                Bg=Rgb(0x34232B); Card=Rgb(0x49303A); Row=Rgb(0x5A3A43); Border=Rgb(0x76505A); Input=Rgb(0x382832); InputHover=Rgb(0x64414A); InputBorder=Rgb(0x815761); Raised=Rgb(0x98636A); Text=Rgb(0xFFF0D8); Dim=Rgb(0xE5C4AD); Faint=Rgb(0xC29B91); Accent=Rgb(0xF5A64A); AccentHover=Rgb(0xFFC36C); AccentDown=Rgb(0xD98436); AccentSoft=Rgb(0x603B38); Primary=Rgb(0xFFF0D8); PrimaryHover=Rgb(0xFFFFFF); PrimaryDown=Rgb(0xE9D6BE); Danger=Rgb(0xFF8C78);
            }
            else if (String.Equals(CurrentName, "Sunrise", StringComparison.OrdinalIgnoreCase))
            {
                Bg=Rgb(0xFFF1D8); Card=Rgb(0xFFF9EA); Row=Rgb(0xF6E5C5); Border=Rgb(0xE5CFA8); Input=Rgb(0xFFFDF5); InputHover=Rgb(0xF8E9CC); InputBorder=Rgb(0xD8C39B); Raised=Rgb(0xD9BD88); Text=Rgb(0x46372B); Dim=Rgb(0x79634E); Faint=Rgb(0xA18A70); Accent=Rgb(0xD98A32); AccentHover=Rgb(0xEC9E42); AccentDown=Rgb(0xB96E22); AccentSoft=Rgb(0xF7DFC0); Primary=Rgb(0x4B3A2C); PrimaryHover=Rgb(0x34271E); PrimaryDown=Rgb(0x65513D); Danger=Rgb(0xB94D42);
            }
            else // Light: cream/charcoal analog-instrument palette from the reference
            {
                CurrentName = "Light";
                Bg=Rgb(0xE8E5DC); Card=Rgb(0xF7F5EE); Row=Rgb(0xE7E3D8); Border=Rgb(0xC9C5BA); Input=Rgb(0xF0EEE7); InputHover=Rgb(0xE5E1D7); InputBorder=Rgb(0xB8B4A9); Raised=Rgb(0x55534D); Text=Rgb(0x292A27); Dim=Rgb(0x66665F); Faint=Rgb(0x89877E); Accent=Rgb(0xDDAA36); AccentHover=Rgb(0xEFC04C); AccentDown=Rgb(0xB98522); AccentSoft=Rgb(0xF4E5B8); Primary=Rgb(0x33332F); PrimaryHover=Rgb(0x171815); PrimaryDown=Rgb(0x4A4943); Danger=Rgb(0xB94D42);
            }
        }
        public static void Recolor(Control root)
        {
            if (root == null) return;
            root.BackColor = Bg; root.ForeColor = Text;
            foreach (Control c in root.Controls)
            {
                if (c is Panel || c is GroupBox) c.BackColor = Card;
                else if (c is Label) c.BackColor = Color.Transparent;
                else c.BackColor = Input;
                c.ForeColor = Text;
                RecolorChildren(c);
            }
            root.Invalidate(true);
        }
        static void RecolorChildren(Control root)
        {
            foreach (Control c in root.Controls)
            {
                if (c is Panel || c is GroupBox) c.BackColor = Card;
                else if (c is Label) c.BackColor = Color.Transparent;
                else c.BackColor = Input;
                c.ForeColor = Text;
                RecolorChildren(c);
            }
        }
        public static Font Base, Semi, Small, Caption, Title;
        static bool ready;

        public static void Init()
        {
            if (ready) return;
            try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) S = Math.Max(1f, g.DpiX / 96f); }
            catch { S = 1f; }
            // Never use italic — Regular or Bold only.
            Base = MakeFont(9f, false);
            Semi = MakeFont(9f, true);
            Small = MakeFont(8.25f, false);
            Caption = MakeFont(7.5f, true);
            Title = MakeFont(13f, true);
            ready = true;
        }

        static Font MakeFont(float size, bool bold)
        {
            // Prefer Segoe UI; always FontStyle.Regular or Bold (no italic/oblique).
            try
            {
                return new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            }
            catch
            {
                return new Font(SystemFonts.MessageBoxFont.FontFamily, size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            }
        }

        public static int D(double v) { return (int)Math.Round(v * S); }

        static Color Rgb(int rgb) { return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        public static GraphicsPath RoundPath(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d < 1) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRound(Graphics g, Rectangle r, int radius, Color fill, Color border)
        {
            if (r.Width <= 1 || r.Height <= 1) return;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = RoundPath(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f), radius))
            {
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                if (border != fill) using (Pen pen = new Pen(border)) g.DrawPath(pen, p);
            }
            g.SmoothingMode = old;
        }

        public static void Lines(Graphics g, Color color, float width, params PointF[] pts)
        {
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen p = new Pen(color, width))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                g.DrawLines(p, pts);
            }
            g.SmoothingMode = old;
        }

        public static void Chevron(Graphics g, Rectangle r, Color c)
        {
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f, s = 3.5f * S;
            Lines(g, c, 1.5f * S, new PointF(cx - s, cy - s / 2), new PointF(cx, cy + s / 2), new PointF(cx + s, cy - s / 2));
        }

        public static ContextMenuStrip MakeMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Renderer = new DarkMenuRenderer();
            m.Font = Base;
            m.BackColor = Card;
            m.ForeColor = Text;
            m.ShowImageMargin = false;
            m.ShowCheckMargin = false;
            m.Padding = new Padding(D(4), D(4), D(4), D(4));
            return m;
        }

        public static ToolTip MakeToolTip()
        {
            ToolTip t = new ToolTip();
            t.OwnerDraw = true;
            t.InitialDelay = 500;
            t.AutoPopDelay = 12000;
            t.Popup += delegate (object s, PopupEventArgs e)
            {
                string text = t.GetToolTip(e.AssociatedControl);
                Size sz = TextRenderer.MeasureText(text, Small, new Size(D(320), 1000), TextFormatFlags.WordBreak);
                e.ToolTipSize = new Size(sz.Width + D(16), sz.Height + D(12));
            };
            t.Draw += delegate (object s, DrawToolTipEventArgs e)
            {
                using (SolidBrush b = new SolidBrush(Raised)) e.Graphics.FillRectangle(b, e.Bounds);
                using (Pen p = new Pen(InputBorder)) e.Graphics.DrawRectangle(p, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
                Rectangle r = new Rectangle(D(8), D(6), e.Bounds.Width - D(16), e.Bounds.Height - D(12));
                TextRenderer.DrawText(e.Graphics, e.ToolTipText, Small, r, Text, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            };
            return t;
        }
    }

    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkMenuColors()) { RoundedEdges = false; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(Theme.Card)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (Pen p = new Pen(Theme.InputBorder)) e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            Rectangle r = new Rectangle(Theme.D(2), 0, e.Item.Width - Theme.D(4), e.Item.Height);
            Theme.FillRound(e.Graphics, r, Theme.D(4), Theme.InputHover, Theme.InputHover);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            ToolStripMenuItem mi = e.Item as ToolStripMenuItem;
            bool secondColumn = mi != null && !string.IsNullOrEmpty(mi.ShortcutKeyDisplayString) && e.Text == mi.ShortcutKeyDisplayString;
            if (e.Item is ToolStripLabel || secondColumn) e.TextColor = Theme.Faint;
            else if (!e.Item.Enabled) e.TextColor = Theme.Faint;
            else e.TextColor = mi != null && mi.Checked ? Theme.Accent : Theme.Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) { }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (Pen p = new Pen(Theme.Border)) e.Graphics.DrawLine(p, Theme.D(6), y, e.Item.Width - Theme.D(6), y);
        }
    }

    internal sealed class DarkMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Theme.Card; } }
        public override Color ImageMarginGradientBegin { get { return Theme.Card; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.Card; } }
        public override Color ImageMarginGradientEnd { get { return Theme.Card; } }
        public override Color MenuBorder { get { return Theme.InputBorder; } }
        public override Color MenuItemBorder { get { return Theme.InputHover; } }
        public override Color MenuItemSelected { get { return Theme.InputHover; } }
        public override Color SeparatorDark { get { return Theme.Border; } }
        public override Color SeparatorLight { get { return Theme.Border; } }
    }

    internal static class Native
    {
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hwnd, string subAppName, string subIdList);
        [DllImport("user32.dll")]
        static extern bool EnableWindow(IntPtr hwnd, bool enable);

        public static void DarkTitleBar(IntPtr hwnd)
        {
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(hwnd, 20, ref on, 4) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, 4);
            }
            catch { } // older Windows: keep the normal title bar
        }

        public static void DarkScrollbars(Control c)
        {
            try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { }
        }

        public static IntPtr VegasHandle()
        {
            try { return Process.GetCurrentProcess().MainWindowHandle; } catch { return IntPtr.Zero; }
        }

        public static IWin32Window VegasWindow()
        {
            IntPtr h = VegasHandle();
            return h == IntPtr.Zero ? null : new WindowHandle(h);
        }

        public static void Enable(IntPtr hwnd, bool on)
        {
            if (hwnd == IntPtr.Zero) return;
            try { EnableWindow(hwnd, on); } catch { }
        }

        sealed class WindowHandle : IWin32Window
        {
            readonly IntPtr handle;
            public WindowHandle(IntPtr h) { handle = h; }
            public IntPtr Handle { get { return handle; } }
        }
    }

    /// <summary>Base for hand-painted controls.</summary>
    internal abstract class Painted : Control
    {
        protected bool Hover, Pressed;

        protected Painted()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Font = Theme.Base;
            ForeColor = Theme.Text;
            Cursor = Cursors.Hand;
            TabStop = true;
        }

        protected Color Behind { get { return Parent != null ? Parent.BackColor : Theme.Bg; } }

        protected override void OnMouseEnter(EventArgs e) { Hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { Hover = false; Pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Pressed = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { Pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    }

    internal enum BtnKind { Primary, Secondary, Ghost }

    internal sealed class Btn : Painted, IButtonControl
    {
        public BtnKind Kind;
        DialogResult result = DialogResult.None;

        public Btn(string text, BtnKind kind) { Text = text; Kind = kind; }

        public DialogResult DialogResult { get { return result; } set { result = value; } }
        public void NotifyDefault(bool value) { }
        public void PerformClick() { if (Enabled && Visible) OnClick(EventArgs.Empty); }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Form f = FindForm();
            if (f != null && result != DialogResult.None) f.DialogResult = result;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space) { PerformClick(); e.Handled = true; }
            base.OnKeyDown(e);
        }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Behind);
            Color bg, fg, border;
            if (Kind == BtnKind.Primary)
            {
                bg = !Enabled ? Theme.Input : Pressed ? Theme.PrimaryDown : Hover ? Theme.PrimaryHover : Theme.Primary;
                fg = Enabled ? Theme.Bg : Theme.Faint;
                border = bg;
            }
            else if (Kind == BtnKind.Secondary)
            {
                bg = !Enabled ? Theme.Card : Pressed ? Theme.Input : Hover ? Theme.InputHover : Theme.Input;
                fg = Enabled ? Theme.Text : Theme.Faint;
                border = Enabled ? Theme.InputBorder : Theme.Border;
            }
            else
            {
                bg = Enabled && (Hover || Pressed) ? Theme.InputHover : Behind;
                fg = !Enabled ? Theme.Faint : Hover ? Theme.Text : Theme.Dim;
                border = bg;
            }
            if (Focused && ShowFocusCues && Enabled) border = Theme.Accent;
            Theme.FillRound(g, ClientRectangle, Theme.D(5), bg, border);
            TextRenderer.DrawText(g, Text, Kind == BtnKind.Primary ? Theme.Semi : Font, ClientRectangle, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>Small round "x" (remove) button.</summary>
    internal sealed class IconBtn : Painted
    {
        public IconBtn() { TabStop = false; }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Behind);
            if (Hover) Theme.FillRound(g, ClientRectangle, Theme.D(6), Theme.InputHover, Theme.InputHover);
            Color c = Hover ? Theme.Danger : Theme.Dim;
            float cx = Width / 2f, cy = Height / 2f, s = 4f * Theme.S;
            Theme.Lines(g, c, 1.6f * Theme.S, new PointF(cx - s, cy - s), new PointF(cx + s, cy + s));
            Theme.Lines(g, c, 1.6f * Theme.S, new PointF(cx + s, cy - s), new PointF(cx - s, cy + s));
        }
    }

    /// <summary>Row of mutually exclusive options.</summary>
    internal sealed class Segmented : Painted
    {
        string[] items;
        int sel, hot = -1;
        public event EventHandler Changed;

        public Segmented(params string[] items) { this.items = items; }

        public void SetItems(params string[] newItems)
        {
            if (newItems == null || newItems.Length == 0) return;
            int old = sel;
            items = newItems;
            sel = Math.Max(0, Math.Min(items.Length - 1, old));
            Invalidate();
        }

        public string[] GetItems()
        {
            return items;
        }

        public int Value
        {
            get { return sel; }
            set
            {
                int v = Math.Max(0, Math.Min(items.Length - 1, value));
                if (v == sel) return;
                sel = v;
                Invalidate();
                if (Changed != null) Changed(this, EventArgs.Empty);
            }
        }

        Rectangle Slot(int i)
        {
            // Proportional slots by measured text so long translations are not clipped.
            int n = items.Length;
            if (n <= 0) return Rectangle.Empty;
            int[] weights = new int[n];
            int sum = 0;
            for (int k = 0; k < n; k++)
            {
                weights[k] = Math.Max(Theme.D(36), TextRenderer.MeasureText(items[k] ?? "", Theme.Semi).Width + Theme.D(20));
                sum += weights[k];
            }
            if (sum <= 0) sum = 1;
            int x = 0;
            for (int k = 0; k < i; k++)
                x += Math.Max(1, (int)Math.Round(weights[k] * (double)Width / sum));
            int w = (i == n - 1) ? Width - x : Math.Max(1, (int)Math.Round(weights[i] * (double)Width / sum));
            return new Rectangle(x, 0, w, Height);
        }

        int SlotAt(Point p)
        {
            for (int i = 0; i < items.Length; i++) if (Slot(i).Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = SlotAt(e.Location);
            if (h != hot) { hot = h; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { hot = -1; base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            int i = SlotAt(e.Location);
            if (i >= 0 && e.Button == MouseButtons.Left) { Focus(); Value = i; }
            base.OnMouseDown(e);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return keyData == Keys.Left || keyData == Keys.Right || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Left) Value = sel - 1;
            else if (e.KeyCode == Keys.Right) Value = sel + 1;
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Behind);
            Theme.FillRound(g, ClientRectangle, Theme.D(7), Theme.Input, Focused && ShowFocusCues ? Theme.Accent : Theme.InputBorder);
            int inset = Theme.D(3);
            for (int i = 0; i < items.Length; i++)
            {
                Rectangle r = Slot(i);
                Rectangle inner = new Rectangle(r.X + inset, r.Y + inset, r.Width - inset * 2, r.Height - inset * 2);
                Color fg = Theme.Dim;
                if (i == sel)
                {
                    Theme.FillRound(g, inner, Theme.D(5), Theme.Raised, Theme.Raised);
                    fg = Color.White;
                }
                else if (i == hot)
                {
                    Theme.FillRound(g, inner, Theme.D(5), Theme.InputHover, Theme.InputHover);
                    fg = Theme.Text;
                }
                TextRenderer.DrawText(g, items[i], i == sel ? Theme.Semi : Theme.Base, r, fg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.NoPrefix);
            }
        }
    }

    internal sealed class Toggle : Painted
    {
        bool on;
        public event EventHandler Changed;

        public bool Checked
        {
            get { return on; }
            set { if (value == on) return; on = value; Invalidate(); if (Changed != null) Changed(this, EventArgs.Empty); }
        }

        protected override void OnClick(EventArgs e) { Focus(); Checked = !on; base.OnClick(e); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space) { Checked = !on; e.Handled = true; }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Behind);
            // on = white track with a black knob, off = dark track with a grey knob
            Color track = !Enabled ? Theme.Input : on ? (Hover ? Theme.PrimaryHover : Theme.Primary) : (Hover ? Theme.Raised : Theme.InputBorder);
            Theme.FillRound(g, ClientRectangle, Height / 2, track, Focused && ShowFocusCues ? Theme.Accent : track);
            int k = Height - Theme.D(6);
            int x = on ? Width - Theme.D(3) - k : Theme.D(3);
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush b = new SolidBrush(!Enabled ? Theme.Faint : on ? Theme.Bg : Theme.Dim)) g.FillEllipse(b, x, Theme.D(3), k, k);
            g.SmoothingMode = old;
        }
    }

    /// <summary>Dark drop-down list (opens a dark menu).</summary>
    internal sealed class Dropdown : Painted
    {
        public readonly List<string> Items = new List<string>();
        public string Placeholder = "", EmptyText = "Nothing here";
        int sel = -1;
        public event EventHandler Changed;

        public Dropdown(string[] items)
        {
            Items.AddRange(items);
            if (Items.Count > 0) sel = 0;
        }

        public int Value
        {
            get { return sel; }
            set
            {
                int v = value < -1 ? -1 : value >= Items.Count ? Items.Count - 1 : value;
                if (v == sel) return;
                sel = v;
                Invalidate();
                if (Changed != null) Changed(this, EventArgs.Empty);
            }
        }

        public void SetValueSilently(int v)
        {
            sel = v < -1 ? -1 : v >= Items.Count ? Items.Count - 1 : v;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) Open();
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return keyData == Keys.Up || keyData == Keys.Down || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down && Items.Count > 0) Value = Math.Min(Items.Count - 1, sel + 1);
            else if (e.KeyCode == Keys.Up && Items.Count > 0) Value = Math.Max(0, sel - 1);
            else if (e.KeyCode == Keys.Space || e.KeyCode == Keys.F4) Open();
            base.OnKeyDown(e);
        }

        void Open()
        {
            Focus();
            ContextMenuStrip menu = Theme.MakeMenu();
            menu.MinimumSize = new Size(Width, 0);
            if (Items.Count == 0)
            {
                ToolStripMenuItem none = new ToolStripMenuItem(EmptyText);
                none.Enabled = false;
                menu.Items.Add(none);
            }
            for (int i = 0; i < Items.Count; i++)
            {
                int index = i;
                ToolStripMenuItem item = new ToolStripMenuItem(Items[i]);
                item.Checked = i == sel;
                item.Padding = new Padding(Theme.D(4), Theme.D(3), Theme.D(4), Theme.D(3));
                item.Click += delegate { Value = index; };
                menu.Items.Add(item);
            }
            menu.Closed += delegate { BeginInvoke(new MethodInvoker(menu.Dispose)); };
            menu.Show(this, new Point(0, Height + Theme.D(2)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Behind);
            Color border = Focused && ShowFocusCues ? Theme.Accent : Hover && Enabled ? Theme.Raised : Theme.InputBorder;
            Theme.FillRound(g, ClientRectangle, Theme.D(6), Enabled ? (Hover ? Theme.InputHover : Theme.Input) : Theme.Card, border);
            bool empty = sel < 0 || sel >= Items.Count;
            string text = empty ? Placeholder : Items[sel];
            Rectangle tr = new Rectangle(Theme.D(10), 0, Width - Theme.D(34), Height);
            TextRenderer.DrawText(g, text, Font, tr, !Enabled ? Theme.Faint : empty ? Theme.Dim : Theme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            Theme.Chevron(g, new Rectangle(Width - Theme.D(26), 0, Theme.D(16), Height), Theme.Dim);
        }
    }

    internal sealed class InnerTextBox : TextBox
    {
        protected override bool IsInputKey(Keys keyData)
        {
            Keys k = keyData & Keys.KeyCode;
            return k == Keys.Enter || k == Keys.Up || k == Keys.Down || base.IsInputKey(keyData);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            if (e.KeyChar == '\r') e.Handled = true; // no beep
            base.OnKeyPress(e);
        }
    }

    /// <summary>Dark single-line text box.</summary>
    internal class Field : Control
    {
        protected readonly InnerTextBox Box;

        public Field()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Box = new InnerTextBox();
            Box.BorderStyle = BorderStyle.None;
            Box.BackColor = Theme.Input;
            Box.ForeColor = Theme.Text;
            Box.Font = Theme.Base;
            Box.GotFocus += delegate { Invalidate(); };
            Box.LostFocus += delegate { Commit(); Invalidate(); };
            Box.KeyDown += BoxKeyDown;
            Controls.Add(Box);
            Cursor = Cursors.IBeam;
        }

        public override string Text
        {
            get { return Box == null ? "" : Box.Text; }
            set { if (Box != null) Box.Text = value; }
        }

        public void FocusAndSelectAll() { Box.Focus(); Box.SelectAll(); }

        protected Color Behind { get { return Parent != null ? Parent.BackColor : Theme.Bg; } }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int pad = Theme.D(8);
            Box.SetBounds(pad, Math.Max(0, (Height - Box.Height) / 2), Math.Max(1, Width - pad * 2), Box.Height);
        }

        protected override void OnMouseDown(MouseEventArgs e) { Box.Focus(); base.OnMouseDown(e); }

        protected override void OnEnabledChanged(EventArgs e)
        {
            Box.BackColor = Enabled ? Theme.Input : Theme.Card;
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Behind);
            Theme.FillRound(e.Graphics, ClientRectangle, Theme.D(6), Enabled ? Theme.Input : Theme.Card,
                Box.Focused ? Theme.Accent : Enabled ? Theme.InputBorder : Theme.Border);
        }

        protected virtual void Commit() { }

        public void CommitNow() { Commit(); }

        protected virtual void BoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { Commit(); Box.SelectAll(); e.Handled = true; e.SuppressKeyPress = true; }
        }
    }

    /// <summary>Number box: type, arrow keys, or mouse wheel (Shift = x10).</summary>
    internal sealed class NumBox : Field
    {
        double current, min, max, step;
        readonly int decimals;
        public event EventHandler ValueChanged;

        public NumBox(double value, double min, double max, double step, int decimals)
        {
            this.min = min;
            this.max = max;
            this.step = step;
            this.decimals = decimals;
            Box.TextAlign = HorizontalAlignment.Center;
            Box.MouseWheel += delegate (object s, MouseEventArgs e)
            {
                if (!Box.Focused) return;
                Commit();
                Set(current + Math.Sign(e.Delta) * this.step * (ModifierKeys == Keys.Shift ? 10 : 1), true);
                HandledMouseEventArgs h = e as HandledMouseEventArgs;
                if (h != null) h.Handled = true;
            };
            Set(value, false);
            Box.Text = Format(current);
        }

        public double Value { get { return current; } set { Set(value, true); } }

        void Set(double v, bool notify)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) v = current;
            v = Math.Round(Math.Max(min, Math.Min(max, v)), decimals);
            bool changed = v != current;
            current = v;
            if (Box != null) Box.Text = Format(v);
            if (changed && notify && ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }

        string Format(double v)
        {
            return v.ToString(decimals > 0 ? "0." + new string('#', decimals) : "0", CultureInfo.InvariantCulture);
        }

        protected override void Commit()
        {
            double v;
            if (double.TryParse(Box.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) Set(v, true);
            else Box.Text = Format(current);
        }

        protected override void BoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down)
            {
                Commit();
                Set(current + (e.KeyCode == Keys.Up ? step : -step) * (e.Shift ? 10 : 1), true);
                Box.SelectAll();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            base.BoxKeyDown(sender, e);
        }
    }

    /// <summary>Time box: accepts 1:23.456, 83.456 or 1:02:03.5.</summary>
    internal sealed class TimeField : Field
    {
        double ms;

        public TimeField() { Box.TextAlign = HorizontalAlignment.Center; Box.Text = Format(0); }

        public double Milliseconds
        {
            get { return ms; }
            set { ms = Math.Max(0, value); Box.Text = Format(ms); }
        }

        protected override void Commit()
        {
            double v = Parse(Box.Text);
            if (!double.IsNaN(v)) ms = v;
            Box.Text = Format(ms);
        }

        public static double Parse(string s)
        {
            if (string.IsNullOrEmpty(s)) return double.NaN;
            string[] parts = s.Trim().Replace(',', '.').Split(':');
            if (parts.Length > 3) return double.NaN;
            double total = 0;
            foreach (string part in parts)
            {
                double x;
                if (!double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out x) || x < 0) return double.NaN;
                total = total * 60 + x;
            }
            return total * 1000;
        }

        public static string Format(double ms)
        {
            long t = (long)Math.Round(Math.Max(0, ms));
            long h = t / 3600000, m = t / 60000 % 60, s = t / 1000 % 60, f = t % 1000;
            return h > 0 ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}.{3:000}", h, m, s, f)
                         : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}.{2:000}", m, s, f);
        }
    }

    /// <summary>Rounded section with a small caption.</summary>
    internal sealed class Card : Panel
    {
        readonly string title;

        public Card(string title)
        {
            this.title = title.ToUpperInvariant();
            BackColor = Theme.Card;
            DoubleBuffered = true;
            SetStyle(ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent != null ? Parent.BackColor : Theme.Bg);
            Theme.FillRound(e.Graphics, ClientRectangle, Theme.D(6), Theme.Card, Theme.Border);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            TextRenderer.DrawText(e.Graphics, title, Theme.Caption, new Point(Theme.D(14), Theme.D(12)), Theme.Faint, TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>Reference picture for the pose editors: a frame of the selected clip, rendered by VEGAS once.</summary>
    internal static class FrameRef
    {
        public static int Width = 1920, Height = 1080;
        public static Func<Image> Loader;
        static Image cached;
        static bool tried;

        public static Image Image
        {
            get
            {
                if (!tried)
                {
                    tried = true;
                    try { if (Loader != null) cached = Loader(); } catch { cached = null; }
                }
                return cached;
            }
        }
    }

    /// <summary>
    /// VEGAS Pan/Crop, in miniature: the dotted box is the camera. Drag inside it to move, drag a handle to
    /// scale, drag outside it to rotate (Shift snaps to 15 degrees), scroll to zoom, double-click to reset.
    /// The inset shows the result.
    /// </summary>
    internal sealed class PoseEditor : Control
    {
        Pose pose = Pose.Identity;
        public event EventHandler PoseChanged;

        enum Drag { None, Move, Scale, Rotate }
        Drag drag;
        Pose start;
        PointF startPt;
        double startDist, startAngle;

        public PoseEditor()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Theme.Input;
        }

        public Pose Value
        {
            get { return pose; }
            set { pose = value; Invalidate(); }
        }

        void Set(Pose p)
        {
            p.Zoom = Math.Max(5, Math.Min(2000, p.Zoom));
            pose = p;
            Invalidate();
            if (PoseChanged != null) PoseChanged(this, EventArgs.Empty);
        }

        static double FW { get { return Math.Max(16, FrameRef.Width); } }
        static double FH { get { return Math.Max(16, FrameRef.Height); } }

        // ---- geometry: frame coordinates (project pixels, y down) <-> screen

        float ViewScale { get { return (float)Math.Max(0.01, Math.Min((Width - 24) / (FW * 1.8), (Height - 24) / (FH * 1.8))); } }

        PointF Origin
        {
            get { float s = ViewScale; return new PointF(Width / 2f - (float)(FW * s / 2), Height / 2f - (float)(FH * s / 2)); }
        }

        PointF ToScreen(double x, double y) { PointF o = Origin; float s = ViewScale; return new PointF(o.X + (float)x * s, o.Y + (float)y * s); }
        PointF ToFrame(Point p) { PointF o = Origin; float s = ViewScale; return new PointF((p.X - o.X) / s, (p.Y - o.Y) / s); }

        double BoxW(Pose p) { return FW * 100 / p.Zoom; }
        double BoxH(Pose p) { return FH * 100 / p.Zoom; }
        PointF BoxCenter(Pose p) { return new PointF((float)(FW / 2 - p.X / 100 * BoxW(p)), (float)(FH / 2 + p.Y / 100 * BoxH(p))); }

        Pose FromCenter(Pose p, double cx, double cy)
        {
            p.X = (FW / 2 - cx) / BoxW(p) * 100;
            p.Y = (cy - FH / 2) / BoxH(p) * 100;
            return p;
        }

        /// <summary>Box corners and edge midpoints in frame coordinates: 0-3 corners (TL,TR,BR,BL), 4-7 edges.</summary>
        PointF[] Handles(Pose p)
        {
            PointF c = BoxCenter(p);
            double w = BoxW(p) / 2, h = BoxH(p) / 2, a = -p.Angle * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a);
            double[,] d = { { -w, -h }, { w, -h }, { w, h }, { -w, h }, { 0, -h }, { w, 0 }, { 0, h }, { -w, 0 } };
            PointF[] r = new PointF[8];
            for (int i = 0; i < 8; i++)
                r[i] = new PointF((float)(c.X + d[i, 0] * cos - d[i, 1] * sin), (float)(c.Y + d[i, 0] * sin + d[i, 1] * cos));
            return r;
        }

        bool InsideBox(PointF f)
        {
            PointF c = BoxCenter(pose);
            double a = pose.Angle * Math.PI / 180, dx = f.X - c.X, dy = f.Y - c.Y;
            double lx = dx * Math.Cos(a) - dy * Math.Sin(a), ly = dx * Math.Sin(a) + dy * Math.Cos(a);
            return Math.Abs(lx) <= BoxW(pose) / 2 && Math.Abs(ly) <= BoxH(pose) / 2;
        }

        Drag HitTest(Point p)
        {
            PointF[] hs = Handles(pose);
            foreach (PointF h in hs)
            {
                PointF s = ToScreen(h.X, h.Y);
                if (Math.Abs(s.X - p.X) <= Theme.D(7) && Math.Abs(s.Y - p.Y) <= Theme.D(7)) return Drag.Scale;
            }
            return InsideBox(ToFrame(p)) ? Drag.Move : Drag.Rotate;
        }

        // ---- mouse

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button != MouseButtons.Left) return;
            drag = HitTest(e.Location);
            start = pose;
            startPt = ToFrame(e.Location);
            PointF c = BoxCenter(pose);
            startDist = Math.Max(1, Math.Sqrt(Sq(startPt.X - c.X) + Sq(startPt.Y - c.Y)));
            startAngle = Math.Atan2(startPt.Y - c.Y, startPt.X - c.X);
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (drag == Drag.None)
            {
                Drag h = HitTest(e.Location);
                Cursor = h == Drag.Move ? Cursors.SizeAll : h == Drag.Scale ? Cursors.SizeNWSE : Cursors.Hand;
                return;
            }
            PointF f = ToFrame(e.Location);
            PointF c0 = BoxCenter(start);
            Pose p = start;
            if (drag == Drag.Move)
                p = FromCenter(start, c0.X + (f.X - startPt.X), c0.Y + (f.Y - startPt.Y));
            else if (drag == Drag.Scale)
            {
                double dist = Math.Max(1, Math.Sqrt(Sq(f.X - c0.X) + Sq(f.Y - c0.Y)));
                p.Zoom = Math.Max(5, Math.Min(2000, start.Zoom * startDist / dist));
                p = FromCenter(p, c0.X, c0.Y);                       // scale about the box's own center
            }
            else
            {
                double a = Math.Atan2(f.Y - c0.Y, f.X - c0.X);
                double deg = start.Angle - (a - startAngle) * 180 / Math.PI;
                if ((ModifierKeys & Keys.Shift) != 0) deg = Math.Round(deg / 15) * 15;
                p.Angle = Math.Round(deg, 2);
            }
            p.X = Math.Round(p.X, 2);
            p.Y = Math.Round(p.Y, 2);
            p.Zoom = Math.Round(p.Zoom, 2);
            Set(p);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            drag = Drag.None;
            Capture = false;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            PointF c = BoxCenter(pose);
            Pose p = pose;
            p.Zoom = Math.Round(Math.Max(5, Math.Min(2000, p.Zoom * (e.Delta > 0 ? 1.05 : 1 / 1.05))), 2);
            Set(FromCenter(p, c.X, c.Y));
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e) { base.OnMouseDoubleClick(e); Set(Pose.Identity); }

        static double Sq(double v) { return v * v; }

        // ---- painting

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Card);
            Theme.FillRound(g, ClientRectangle, Theme.D(6), Theme.Input, Focused ? Theme.Accent : Theme.InputBorder);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            System.Drawing.Region old = g.Clip;
            g.SetClip(new Rectangle(1, 1, Width - 2, Height - 2));

            // the source frame
            float s = ViewScale;
            PointF o = Origin;
            RectangleF frame = new RectangleF(o.X, o.Y, (float)(FW * s), (float)(FH * s));
            DrawPicture(g, frame);
            using (Pen p = new Pen(Theme.Raised)) g.DrawRectangle(p, frame.X, frame.Y, frame.Width, frame.Height);

            // the camera box, its handles and the rotation circle
            PointF[] hs = Handles(pose);
            PointF[] corners = new PointF[4];
            for (int i = 0; i < 4; i++) corners[i] = ToScreen(hs[i].X, hs[i].Y);
            PointF c = BoxCenter(pose);
            PointF cs = ToScreen(c.X, c.Y);
            float radius = (float)(Math.Sqrt(Sq(BoxW(pose)) + Sq(BoxH(pose))) / 2 * s * 1.12);
            using (Pen ring = new Pen(Color.FromArgb(90, Theme.Text)))
            {
                ring.DashStyle = DashStyle.Dash;
                g.DrawEllipse(ring, cs.X - radius, cs.Y - radius, radius * 2, radius * 2);
            }
            using (Pen shadow = new Pen(Color.FromArgb(160, 0, 0, 0), 3f)) g.DrawPolygon(shadow, corners);
            using (Pen box = new Pen(Theme.Text, 1.4f))
            {
                box.DashStyle = DashStyle.Dot;
                g.DrawPolygon(box, corners);
            }
            // a small notch marks the top edge, so rotation reads at a glance
            PointF top = ToScreen(hs[4].X, hs[4].Y);
            using (Pen notch = new Pen(Theme.Accent, 2f)) g.DrawLine(notch, top, new PointF(top.X + (cs.X - top.X) * 0.12f, top.Y + (cs.Y - top.Y) * 0.12f));
            int hsz = Theme.D(7);
            foreach (PointF h in hs)
            {
                PointF p = ToScreen(h.X, h.Y);
                RectangleF r = new RectangleF(p.X - hsz / 2f, p.Y - hsz / 2f, hsz, hsz);
                using (SolidBrush b = new SolidBrush(Theme.Text)) g.FillRectangle(b, r);
                using (Pen pen = new Pen(Theme.Bg)) g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            }
            using (Pen cross = new Pen(Theme.Text))
            {
                g.DrawLine(cross, cs.X - Theme.D(5), cs.Y, cs.X + Theme.D(5), cs.Y);
                g.DrawLine(cross, cs.X, cs.Y - Theme.D(5), cs.X, cs.Y + Theme.D(5));
            }

            // result inset
            int iw = Math.Max(Theme.D(120), Width / 4), ih = (int)(iw * FH / FW);
            Rectangle inset = new Rectangle(Width - iw - Theme.D(10), Height - ih - Theme.D(10), iw, ih);
            using (SolidBrush b = new SolidBrush(Color.Black)) g.FillRectangle(b, inset);
            GraphicsState st = g.Save();
            g.SetClip(inset);
            g.TranslateTransform(inset.X + inset.Width / 2f, inset.Y + inset.Height / 2f);
            float k = (float)(inset.Width / FW * pose.Zoom / 100);
            g.ScaleTransform(k, k);
            g.RotateTransform((float)pose.Angle);
            g.TranslateTransform(-c.X, -c.Y);
            DrawPicture(g, new RectangleF(0, 0, (float)FW, (float)FH));
            g.Restore(st);
            using (Pen p = new Pen(Theme.InputBorder)) g.DrawRectangle(p, inset);
            TextRenderer.DrawText(g, "RESULT", Theme.Caption, new Point(inset.X + Theme.D(5), inset.Y + Theme.D(3)), Theme.Text, TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, "Drag to move · handles to scale · outside to rotate · double-click to reset", Theme.Small,
                new Point(Theme.D(10), Theme.D(8)), Theme.Faint, TextFormatFlags.NoPrefix);
            g.Clip = old;
        }

        static void DrawPicture(Graphics g, RectangleF r)
        {
            Image img = FrameRef.Image;
            if (img != null) { g.DrawImage(img, r); return; }
            // no frame to show: a neutral stand-in with thirds and a center mark
            using (LinearGradientBrush b = new LinearGradientBrush(r, Color.FromArgb(58, 64, 74), Color.FromArgb(30, 33, 38), 60f)) g.FillRectangle(b, r);
            using (Pen p = new Pen(Color.FromArgb(70, 255, 255, 255)))
            {
                for (int i = 1; i < 3; i++)
                {
                    g.DrawLine(p, r.X + r.Width * i / 3, r.Y, r.X + r.Width * i / 3, r.Bottom);
                    g.DrawLine(p, r.X, r.Y + r.Height * i / 3, r.Right, r.Y + r.Height * i / 3);
                }
                g.DrawEllipse(p, r.X + r.Width / 2 - r.Height / 8, r.Y + r.Height * 3 / 8, r.Height / 4, r.Height / 4);
            }
            using (Pen p = new Pen(Color.FromArgb(150, Theme.Accent), 2f))
                g.DrawLines(p, new PointF[] { new PointF(r.X + r.Width * 0.06f, r.Y + r.Height * 0.2f), new PointF(r.X + r.Width * 0.06f, r.Y + r.Height * 0.06f), new PointF(r.X + r.Width * 0.12f, r.Y + r.Height * 0.06f) });
        }
    }

    /// <summary>Pose editor plus exact number boxes underneath.</summary>
    internal sealed class PosePanel : Panel
    {
        public readonly PoseEditor Editor = new PoseEditor();
        readonly NumBox zoom, x, y, angle;
        readonly Label[] labels;
        readonly Btn reset;
        bool syncing;
        public event EventHandler PoseChanged;

        public PosePanel(ToolTip tips)
        {
            BackColor = Theme.Card;
            Controls.Add(Editor);
            zoom = Box(100, 5, 2000, 1);
            x = Box(0, -1000, 1000, 1);
            y = Box(0, -1000, 1000, 1);
            angle = Box(0, -3600, 3600, 1);
            labels = new Label[] { Lbl("Zoom"), Lbl("%"), Lbl("X"), Lbl("Y"), Lbl("Angle"), Lbl("°") };
            reset = new Btn("Reset", BtnKind.Ghost);
            reset.Click += delegate { Value = Pose.Identity; Raise(); };
            Controls.Add(reset);
            if (tips != null)
            {
                tips.SetToolTip(zoom, "Picture size. 100% = as is; bigger zooms in (the camera box gets smaller).");
                tips.SetToolTip(x, "Picture position, % of the frame. + is right.");
                tips.SetToolTip(y, "Picture position, % of the frame. + is up.");
                tips.SetToolTip(angle, "Picture rotation in degrees. + is clockwise.");
            }
            Editor.PoseChanged += delegate { Sync(); Raise(); };
            Sync();
        }

        NumBox Box(double v, double min, double max, double step)
        {
            NumBox n = new NumBox(v, min, max, step, 2);
            n.ValueChanged += delegate
            {
                if (syncing) return;
                Editor.Value = new Pose(zoom.Value, x.Value, y.Value, angle.Value);
                Raise();
            };
            Controls.Add(n);
            return n;
        }

        Label Lbl(string text)
        {
            Label l = new Label();
            l.AutoSize = false;
            l.UseMnemonic = false;
            l.ForeColor = Theme.Dim;
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.Text = text;
            Controls.Add(l);
            return l;
        }

        public Pose Value
        {
            get { return Editor.Value; }
            set { Editor.Value = value; Sync(); }
        }

        void Raise() { if (PoseChanged != null) PoseChanged(this, EventArgs.Empty); }

        void Sync()
        {
            syncing = true;
            Pose p = Editor.Value;
            zoom.Value = p.Zoom;
            x.Value = p.X;
            y.Value = p.Y;
            angle.Value = p.Angle;
            syncing = false;
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (reset == null) return;   // still being built
            int row = Theme.D(28), fy = Height - row;
            Editor.SetBounds(0, 0, Width, Math.Max(Theme.D(60), fy - Theme.D(8)));
            int cx = 0;
            Place(labels[0], ref cx, fy, Theme.D(40)); Place(zoom, ref cx, fy, Theme.D(64)); Place(labels[1], ref cx, fy, Theme.D(18));
            cx += Theme.D(8);
            Place(labels[2], ref cx, fy, Theme.D(16)); Place(x, ref cx, fy, Theme.D(64));
            Place(labels[3], ref cx, fy, Theme.D(16)); Place(y, ref cx, fy, Theme.D(64));
            cx += Theme.D(8);
            Place(labels[4], ref cx, fy, Theme.D(40)); Place(angle, ref cx, fy, Theme.D(64)); Place(labels[5], ref cx, fy, Theme.D(14));
            reset.SetBounds(Width - Theme.D(64), fy, Theme.D(64), row);
        }

        static void Place(Control c, ref int cx, int y, int w)
        {
            c.SetBounds(cx, y, w, Theme.D(28));
            cx += w + Theme.D(4);
        }
    }

    /// <summary>Keyframe timeline for the Pan/Crop effect: note start on the left, note end on the right.</summary>
    internal sealed class KeyStrip : Painted
    {
        public EffectSpec Spec;
        int selected, dragging = -1;
        public event EventHandler SelectedChanged, KeysChanged;

        public int Selected
        {
            get { return selected; }
            set { selected = Math.Max(0, Math.Min(Spec.Keys.Count - 1, value)); Invalidate(); if (SelectedChanged != null) SelectedChanged(this, EventArgs.Empty); }
        }

        Rectangle Track { get { int pad = Theme.D(18); return new Rectangle(pad, Theme.D(10), Math.Max(1, Width - pad * 2), Theme.D(22)); } }
        float XOf(double t) { Rectangle r = Track; return r.X + (float)t * r.Width; }
        double TOf(int x) { Rectangle r = Track; return Math.Max(0, Math.Min(1, (x - r.X) / (double)r.Width)); }

        int KeyAt(int x)
        {
            for (int i = 0; i < Spec.Keys.Count; i++) if (Math.Abs(XOf(Spec.Keys[i].T) - x) <= Theme.D(7)) return i;
            return -1;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button != MouseButtons.Left) return;
            int i = KeyAt(e.X);
            if (i < 0)
            {
                double t = Math.Round(TOf(e.X), 3);
                PoseKey k = new PoseKey(t, Spec.PoseAt(t));
                Spec.Keys.Add(k);
                Spec.SortKeys();
                i = Spec.Keys.IndexOf(k);
                if (KeysChanged != null) KeysChanged(this, EventArgs.Empty);
            }
            dragging = i;
            Selected = i;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging < 0 || (e.Button & MouseButtons.Left) == 0) return;
            PoseKey k = Spec.Keys[dragging];
            k.T = Math.Round(TOf(e.X), 3);
            Spec.SortKeys();
            dragging = Spec.Keys.IndexOf(k);
            selected = dragging;
            Invalidate();
            if (KeysChanged != null) KeysChanged(this, EventArgs.Empty);
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragging = -1; }

        public void DeleteSelected()
        {
            if (Spec.Keys.Count <= 1) return;
            Spec.Keys.RemoveAt(selected);
            Selected = Math.Min(selected, Spec.Keys.Count - 1);
            if (KeysChanged != null) KeysChanged(this, EventArgs.Empty);
        }

        protected override bool IsInputKey(Keys keyData) { return keyData == Keys.Left || keyData == Keys.Right || base.IsInputKey(keyData); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete || e.KeyCode == Keys.Back) DeleteSelected();
            else if (e.KeyCode == Keys.Left) Selected = selected - 1;
            else if (e.KeyCode == Keys.Right) Selected = selected + 1;
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Behind);
            Rectangle r = Track;
            Theme.FillRound(g, new Rectangle(r.X - Theme.D(10), r.Y, r.Width + Theme.D(20), r.Height), Theme.D(4), Theme.Input, Focused ? Theme.Accent : Theme.InputBorder);
            int mid = r.Y + r.Height / 2;
            using (Pen p = new Pen(Theme.Raised)) g.DrawLine(p, r.X, mid, r.Right, mid);
            using (Pen p = new Pen(Theme.Border))
                for (int i = 0; i <= 4; i++) g.DrawLine(p, XOf(i / 4.0), r.Y + Theme.D(4), XOf(i / 4.0), r.Bottom - Theme.D(4));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < Spec.Keys.Count; i++)
            {
                float x = XOf(Spec.Keys[i].T), d = Theme.D(i == selected ? 7 : 6);
                PointF[] diamond = { new PointF(x, mid - d), new PointF(x + d, mid), new PointF(x, mid + d), new PointF(x - d, mid) };
                using (SolidBrush b = new SolidBrush(i == selected ? Theme.Text : Theme.Accent)) g.FillPolygon(b, diamond);
                using (Pen p = new Pen(Theme.Bg)) g.DrawPolygon(p, diamond);
            }
            int ly = r.Bottom + Theme.D(4);
            TextRenderer.DrawText(g, "note start", Theme.Small, new Point(r.X - Theme.D(10), ly), Theme.Faint, TextFormatFlags.NoPrefix);
            string end = "note end";
            Size es = TextRenderer.MeasureText(end, Theme.Small);
            TextRenderer.DrawText(g, end, Theme.Small, new Point(r.Right + Theme.D(10) - es.Width, ly), Theme.Faint, TextFormatFlags.NoPrefix);
            if (selected >= 0 && selected < Spec.Keys.Count)
            {
                // where the selected keyframe sits, kept clear of the start / end labels
                string at = Math.Round(Spec.Keys[selected].T * 100) + "%";
                Size s = TextRenderer.MeasureText(at, Theme.Small);
                int sx = (int)XOf(Spec.Keys[selected].T) - s.Width / 2;
                Size ss = TextRenderer.MeasureText("note start", Theme.Small);
                sx = Math.Max(r.X - Theme.D(10) + ss.Width + Theme.D(8), Math.Min(r.Right + Theme.D(10) - es.Width - Theme.D(8) - s.Width, sx));
                TextRenderer.DrawText(g, at, Theme.Small, new Point(sx, ly), Theme.Text, TextFormatFlags.NoPrefix);
            }
        }
    }

    /// <summary>
    /// Semi-Manual Pan/Crop settings: fade in/out, glow, size, rotation, X/Y shift, with curve combos.
    /// Applied via ScaleBy / MoveBy / RotateBy (see Motion.ApplySemiPanCrop).
    /// </summary>
    internal sealed class SemiPanCropDialog : Form
    {
        readonly EffectSpec spec;
        SliderRow fadeIn, fadeOut, glow, glowBright;
        SliderRow startSize, endSize, startRot, endRot, startX, endX, startY, endY;
        ComboBox fadeInCurve, fadeOutCurve, glowCurve, sizeCurve;
        static int D(double v) { return Theme.D(v); }

        SemiPanCropDialog(EffectSpec s)
        {
            int lang = Ui.LangIndex;
            if (lang < 0 || lang > 2) lang = 0;
            string[] curves = CurveNames(lang);

            spec = s;
            Text = DialogTitle(lang);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            try { BackColor = Theme.Card; } catch { try { BackColor = Theme.Bg; } catch { BackColor = SystemColors.Control; } }
            try { Font = Theme.Base; } catch { }
            try { ForeColor = Theme.Text; } catch { }

            Pose start = (s.Keys != null && s.Keys.Count > 0) ? s.Keys[0].P : new Pose(100, 0, 0, 0);
            Pose end = (s.Keys != null && s.Keys.Count > 1) ? s.Keys[s.Keys.Count - 1].P : start;

            int pad = D(12), labelW = D(120), rowH = D(34), gap = D(1);
            int trackW = D(340), numW = D(70), curveW = D(78);
            int contentW = pad + labelW + D(6) + trackW + D(6) + numW + D(6) + curveW + pad;
            int y = D(12);

            fadeIn = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "Fade in", "Появление", "Fundido de entrada"), Clamp(s.A, 0, 100), 0, 100, true, out fadeInCurve);
            fadeOut = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "Fade out", "Исчезновение", "Fundido de salida"), Clamp(s.B, 0, 100), 0, 100, true, out fadeOutCurve);
            glow = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "Glow", "Свечение", "Brillo"), Clamp(s.C, -100, 100), -100, 100, true, out glowCurve);
            glowBright = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "Glow brightness", "Яркость свечения", "Intensidad del brillo"), Clamp(s.D, 0, 200), 0, 200, false, out _unusedCurve);
            startSize = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "Start size", "Начальный размер", "Tamaño inicial"), Clamp(start.Zoom, 0, 200), 0, 200, true, out sizeCurve);
            endSize = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "End size", "Конечный размер", "Tamaño final"), Clamp(end.Zoom, 0, 200), 0, 200, false, out _unusedCurve);
            startRot = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "Start rotation", "Начальный поворот", "Rotación inicial"), Clamp(start.Angle, -360, 360), -360, 360, false, out _unusedCurve);
            endRot = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "End rotation", "Конечный поворот", "Rotación final"), Clamp(end.Angle, -360, 360), -360, 360, false, out _unusedCurve);
            startX = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "Start X shift", "Начальный сдвиг X", "Desplazamiento X inicial"), Clamp(start.X, -100, 100), -100, 100, false, out _unusedCurve);
            endX = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "End X shift", "Конечный сдвиг X", "Desplazamiento X final"), Clamp(end.X, -100, 100), -100, 100, false, out _unusedCurve);
            startY = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "Start Y shift", "Начальный сдвиг Y", "Desplazamiento Y inicial"), Clamp(start.Y, -100, 100), -100, 100, false, out _unusedCurve);
            endY = AddRow(ref y, pad, labelW, trackW, numW, rowH, gap, L(lang, "End Y shift", "Конечный сдвиг Y", "Desplazamiento Y final"), Clamp(end.Y, -100, 100), -100, 100, false, out _unusedCurve);

            SetCurve(fadeInCurve, s.Axis);
            SetCurve(fadeOutCurve, s.Pattern);
            SetCurve(glowCurve, s.Curve);
            SetCurve(sizeCurve, s.Curve);

            y += D(8);
            int btnH = D(30), btnY = y;
            Btn ok = new Btn(L(lang, "OK", "ОК", "Aceptar"), BtnKind.Primary);
            Btn cancel = new Btn(L(lang, "Cancel", "Отмена", "Cancelar"), BtnKind.Secondary);
            ok.SetBounds(contentW - D(168), btnY, D(72), btnH);
            cancel.SetBounds(contentW - D(88), btnY, D(76), btnH);
            ok.Click += delegate { Commit(); DialogResult = DialogResult.OK; Close(); };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(ok);
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;
            ClientSize = new Size(contentW, btnY + btnH + D(14));
        }

        ComboBox _unusedCurve; // sink for out params without curve

        SliderRow AddRow(ref int y, int pad, int labelW, int trackW, int numW, int rowH, int gap,
            string label, double value, int min, int max, bool withCurve, out ComboBox curve)
        {
            Label l = new Label();
            l.AutoSize = false;
            l.Text = label;
            try { l.Font = Theme.Base; l.ForeColor = Theme.Text; } catch { }
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.SetBounds(pad, y, labelW, rowH);
            Controls.Add(l);

            SliderRow row = new SliderRow(min, max, value);
            row.SetBounds(pad + labelW + D(6), y + Math.Max(0, (rowH - D(28)) / 2), trackW + D(6) + numW, D(28));
            Controls.Add(row);

            curve = null;
            if (withCurve)
            {
                ComboBox cb = new ComboBox();
                cb.DropDownStyle = ComboBoxStyle.DropDownList;
                try { cb.Font = Theme.Base; } catch { }
                cb.Items.AddRange(CurveNames(Ui.LangIndex));
                cb.SelectedIndex = 0;
                cb.SetBounds(row.Right + D(6), y + Math.Max(0, (rowH - D(26)) / 2), D(78), D(26));
                Controls.Add(cb);
                curve = cb;
            }
            y += rowH + gap;
            return row;
        }

        static void SetCurve(ComboBox cb, int index)
        {
            if (cb == null) return;
            try
            {
                int n = cb.Items.Count > 0 ? cb.Items.Count : 5;
                cb.SelectedIndex = Math.Max(0, Math.Min(n - 1, index));
            }
            catch { }
        }

        static string L(int lang, string en, string ru, string es)
        {
            if (lang == 1) return ru;
            if (lang == 2) return es;
            return en;
        }

        static string DialogTitle(int lang)
        {
            return L(lang, "Semi-Manual Pan/Crop", "Полуручной Pan/Crop", "Pan/Crop semi-manual");
        }

        static string[] CurveNames(int lang)
        {
            if (lang == 1) return new string[] { "Линейная", "Быстрая", "Медленная", "Плавная", "Резкая" };
            if (lang == 2) return new string[] { "Lineal", "Rápida", "Lenta", "Suave", "Brusca" };
            return new string[] { "Linear", "Fast", "Slow", "Smooth", "Sharp" };
        }

        static int GetCurve(ComboBox cb)
        {
            if (cb == null || cb.SelectedIndex < 0) return 0;
            return cb.SelectedIndex;
        }

        static double Clamp(double v, double lo, double hi)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return lo;
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        void Commit()
        {
            spec.A = fadeIn.Value;
            spec.B = fadeOut.Value;
            spec.C = glow.Value;
            spec.D = glowBright.Value;
            spec.Curve = GetCurve(sizeCurve);
            spec.Axis = GetCurve(fadeInCurve);
            spec.Pattern = GetCurve(fadeOutCurve);
            // glow curve shares Curve field with size in storage; prefer size for motion, glow uses Curve too (OH often same family)
            Pose p0 = new Pose(startSize.Value, startX.Value, startY.Value, startRot.Value);
            Pose p1 = new Pose(endSize.Value, endX.Value, endY.Value, endRot.Value);
            if (spec.Keys == null) spec.Keys = new List<PoseKey>();
            spec.Keys.Clear();
            spec.Keys.Add(new PoseKey(0, p0));
            spec.Keys.Add(new PoseKey(1, p1));
        }

        public static bool Edit(IWin32Window owner, EffectSpec spec)
        {
            try
            {
                using (SemiPanCropDialog d = new SemiPanCropDialog(spec))
                {
                    return d.ShowDialog(owner) == DialogResult.OK;
                }
            }
            catch (Exception ex)
            {
                string msg = ex.GetType().Name + ": " + ex.Message;
                if (ex.InnerException != null) msg += "\n\nInner: " + ex.InnerException.Message;
                msg += "\n\n" + ex.StackTrace;
                string title = DialogTitle(Ui.LangIndex);
                try { MessageBox.Show(owner, msg, title, MessageBoxButtons.OK, MessageBoxIcon.Error); }
                catch { MessageBox.Show(msg, title); }
                return false;
            }
        }
    }

    /// <summary>
    /// Custom-painted slider + numeric box (no system TrackBar white background).
    /// </summary>
    internal sealed class SliderRow : Panel
    {
        readonly int min, max;
        readonly NumericUpDown numeric;
        int current;
        bool dragging;
        public event EventHandler ValueChanged;

        public SliderRow(int min, int max, double value)
        {
            if (min > max) { int t = min; min = max; max = t; }
            this.min = min;
            this.max = max;
            current = (int)Math.Round(value);
            if (current < min) current = min;
            if (current > max) current = max;
            Height = Theme.D(28);
            try { BackColor = Color.Transparent; } catch { }
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

            numeric = new NumericUpDown();
            numeric.Minimum = min;
            numeric.Maximum = max;
            numeric.DecimalPlaces = 0;
            numeric.Increment = 1;
            numeric.Value = current;
            try { numeric.Font = Theme.Base; } catch { }
            numeric.ValueChanged += delegate
            {
                int v = (int)Math.Round(numeric.Value);
                if (v < min) v = min;
                if (v > max) v = max;
                if (v != current)
                {
                    current = v;
                    Invalidate();
                    if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
                }
            };
            Controls.Add(numeric);
        }

        public double Value
        {
            get { return current; }
            set
            {
                int v = (int)Math.Round(value);
                if (v < min) v = min;
                if (v > max) v = max;
                if (v == current) return;
                current = v;
                try { numeric.Value = v; } catch { }
                Invalidate();
            }
        }

        int TrackRight
        {
            get { return Math.Max(Theme.D(40), Width - Theme.D(76)); }
        }

        int ThumbRadius
        {
            get { return Math.Max(Theme.D(6), Theme.D(7)); }
        }

        Rectangle TrackRect
        {
            get
            {
                // Inset left/right by thumb radius so the thumb is never clipped at 0% / 100%
                int r = ThumbRadius;
                int h = Theme.D(6);
                int y = (Height - h) / 2;
                int left = r;
                int right = TrackRight - r;
                int w = Math.Max(Theme.D(16), right - left);
                return new Rectangle(left, y, w, h);
            }
        }

        int ThumbX
        {
            get
            {
                Rectangle tr = TrackRect;
                if (max == min) return tr.Left;
                double t = (current - min) / (double)(max - min);
                return tr.Left + (int)Math.Round(t * tr.Width);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Always read live Theme colours so Light / Dark / Sunset / Sunrise apply
            Color trackBg = Theme.InputBorder;
            Color trackFill = Theme.Accent;
            Color thumb = Theme.Accent;
            Color thumbBorder = Theme.AccentHover;
            try
            {
                Rectangle tr = TrackRect;
                int r = Math.Max(Theme.D(6), tr.Height);
                // Rounded track
                using (GraphicsPath path = RoundRect(tr, tr.Height / 2f))
                using (SolidBrush b = new SolidBrush(trackBg))
                    g.FillPath(b, path);
                int tx = ThumbX;
                int fillW = Math.Max(0, tx - tr.Left);
                if (fillW > 0)
                {
                    Rectangle filled = new Rectangle(tr.Left, tr.Top, fillW, tr.Height);
                    using (GraphicsPath path = RoundRect(filled, tr.Height / 2f))
                    using (SolidBrush b = new SolidBrush(trackFill))
                        g.FillPath(b, path);
                }
                // Thumb fully inside control (TrackRect already inset by radius)
                Rectangle thumbR = new Rectangle(tx - r, tr.Top + tr.Height / 2 - r, r * 2, r * 2);
                using (SolidBrush b = new SolidBrush(thumb))
                    g.FillEllipse(b, thumbR);
                using (Pen p = new Pen(thumbBorder, Math.Max(1f, Theme.D(1))))
                    g.DrawEllipse(p, thumbR);
            }
            catch { }
        }

        static GraphicsPath RoundRect(Rectangle rc, float radius)
        {
            float r = Math.Max(1f, Math.Min(radius, Math.Min(rc.Width, rc.Height) / 2f));
            GraphicsPath path = new GraphicsPath();
            if (rc.Width <= 0 || rc.Height <= 0) { path.AddRectangle(rc); return path; }
            path.AddArc(rc.Left, rc.Top, r * 2, r * 2, 180, 90);
            path.AddArc(rc.Right - r * 2, rc.Top, r * 2, r * 2, 270, 90);
            path.AddArc(rc.Right - r * 2, rc.Bottom - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(rc.Left, rc.Bottom - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                dragging = true;
                Capture = true;
                SetFromMouse(e.X);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging) SetFromMouse(e.X);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragging)
            {
                dragging = false;
                Capture = false;
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            int mid = (min <= 0 && max >= 0) ? 0 : (min + max) / 2;
            Value = mid;
            if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }

        void SetFromMouse(int x)
        {
            Rectangle tr = TrackRect;
            double t = tr.Width <= 0 ? 0 : (x - tr.Left) / (double)tr.Width;
            if (t < 0) t = 0;
            if (t > 1) t = 1;
            int v = min + (int)Math.Round(t * (max - min));
            if (v < min) v = min;
            if (v > max) v = max;
            if (v != current)
            {
                current = v;
                try { numeric.Value = v; } catch { }
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            try
            {
                int numW = Theme.D(70);
                int numH = Theme.D(24);
                numeric.SetBounds(Math.Max(0, Width - numW), Math.Max(0, (Height - numH) / 2), numW, numH);
            }
            catch { }
        }
    }

    /// <summary>The Pan/Crop effect's editor: keyframe strip + pose editor.</summary>
    internal sealed class MotionDialog : Form
    {
        readonly EffectSpec work;
        readonly PosePanel pose;
        readonly KeyStrip strip;
        readonly Btn del, ok, cancel;
        readonly Label hint;

        MotionDialog(EffectSpec spec, ToolTip tips)
        {
            work = spec.Clone();
            if (work.Keys.Count == 0) work.Keys.Add(new PoseKey(0, Pose.Identity));
            Text = "Pan/Crop keyframes";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Card;
            ForeColor = Theme.Text;
            Font = Theme.Base;
            KeyPreview = true;
            MinimumSize = SizeFromClientSize(new Size(Theme.D(560), Theme.D(440)));
            ClientSize = new Size(Theme.D(820), Theme.D(620));

            strip = new KeyStrip();
            strip.Spec = work;
            Controls.Add(strip);
            pose = new PosePanel(tips);
            Controls.Add(pose);
            hint = new Label();
            hint.AutoSize = false;
            hint.ForeColor = Theme.Faint;
            hint.Font = Theme.Small;
            hint.Text = "Click the strip to add a keyframe, drag to move it, Delete to remove it. Keyframes stack on top of Zoom / Rotate / Move.";
            Controls.Add(hint);
            del = new Btn("Delete keyframe", BtnKind.Secondary);
            del.Click += delegate { strip.DeleteSelected(); };
            Controls.Add(del);
            ok = new Btn("Done", BtnKind.Primary);
            ok.DialogResult = DialogResult.OK;
            Controls.Add(ok);
            cancel = new Btn("Cancel", BtnKind.Secondary);
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;

            strip.SelectedChanged += delegate { pose.Value = work.Keys[strip.Selected].P; del.Enabled = work.Keys.Count > 1; };
            strip.KeysChanged += delegate { del.Enabled = work.Keys.Count > 1; };
            pose.PoseChanged += delegate { work.Keys[strip.Selected].P = pose.Value; strip.Invalidate(); };
            strip.Selected = 0;
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Native.DarkTitleBar(Handle); }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (cancel == null) return;   // still being built (cancel is created last)
            int m = Theme.D(16), W = ClientSize.Width, H = ClientSize.Height;
            strip.SetBounds(m, m, W - m * 2, Theme.D(54));
            hint.SetBounds(m, strip.Bottom, W - m * 2, Theme.D(20));
            int foot = H - m - Theme.D(34);
            pose.SetBounds(m, hint.Bottom + Theme.D(6), W - m * 2, Math.Max(Theme.D(120), foot - hint.Bottom - Theme.D(18)));
            ok.SetBounds(W - m - Theme.D(110), foot, Theme.D(110), Theme.D(34));
            cancel.SetBounds(ok.Left - Theme.D(8) - Theme.D(92), foot, Theme.D(92), Theme.D(34));
            del.SetBounds(m, foot, Theme.D(140), Theme.D(34));
        }

        public static bool Edit(IWin32Window owner, EffectSpec spec, ToolTip tips)
        {
            using (MotionDialog d = new MotionDialog(spec, tips))
            {
                if (d.ShowDialog(owner) != DialogResult.OK) return false;
                d.work.SortKeys();
                spec.Keys = d.work.Keys;
                return true;
            }
        }
    }

    /// <summary>Flat tabs with an underline, VEGAS-style.</summary>
    internal sealed class TabStrip : Painted
    {
        string[] items;
        int sel, hot = -1;
        public event EventHandler Changed;

        public TabStrip(params string[] items) { this.items = items; TabStop = false; }

        public void SetItems(params string[] newItems)
        {
            if (newItems == null || newItems.Length == 0) return;
            int old = sel;
            items = newItems;
            sel = Math.Max(0, Math.Min(items.Length - 1, old));
            Invalidate();
        }

        public int Value
        {
            get { return sel; }
            set
            {
                int v = Math.Max(0, Math.Min(items.Length - 1, value));
                if (v == sel) return;
                sel = v;
                Invalidate();
                if (Changed != null) Changed(this, EventArgs.Empty);
            }
        }

        Rectangle Slot(int i)
        {
            int x = Theme.D(6);
            for (int k = 0; k < items.Length; k++)
            {
                int w = TextRenderer.MeasureText(items[k], Theme.Semi).Width + Theme.D(26);
                if (k == i) return new Rectangle(x, 0, w, Height);
                x += w;
            }
            return Rectangle.Empty;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = -1;
            for (int i = 0; i < items.Length; i++) if (Slot(i).Contains(e.Location)) h = i;
            if (h != hot) { hot = h; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { hot = -1; base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            for (int i = 0; i < items.Length; i++) if (Slot(i).Contains(e.Location) && e.Button == MouseButtons.Left) Value = i;
            base.OnMouseDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Behind);
            using (Pen p = new Pen(Theme.Border)) g.DrawLine(p, 0, Height - 1, Width, Height - 1);
            for (int i = 0; i < items.Length; i++)
            {
                Rectangle r = Slot(i);
                Color fg = i == sel ? Theme.Text : i == hot ? Theme.Text : Theme.Dim;
                TextRenderer.DrawText(g, items[i], i == sel ? Theme.Semi : Theme.Base, r, fg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                if (i == sel)
                    using (SolidBrush b = new SolidBrush(Theme.Accent))
                        g.FillRectangle(b, r.X + Theme.D(10), Height - Theme.D(3), r.Width - Theme.D(20), Theme.D(2));
            }
        }
    }

    /// <summary>Checklist of FL channels: "[x] Ch 3  Lead   steps".</summary>
    internal sealed class ChannelList : ListBox
    {
        List<Part> parts = new List<Part>();
        bool[] picked = new bool[0];
        int hot = -1;
        public event EventHandler PickedChanged;
        public Converter<Part, string> SourceTag;   // "subclip", "no clip" or ""

        public ChannelList()
        {
            DrawMode = DrawMode.OwnerDrawFixed;
            BorderStyle = BorderStyle.None;
            BackColor = Theme.Card;
            ForeColor = Theme.Text;
            Font = Theme.Base;
            IntegralHeight = false;
            ItemHeight = Math.Min(255, Theme.D(30));
            SelectionMode = System.Windows.Forms.SelectionMode.None;
            Cursor = Cursors.Hand;
        }

        public void SetParts(List<Part> parts, bool[] picked)
        {
            this.parts = parts;
            this.picked = picked;
            BeginUpdate();
            Items.Clear();
            foreach (Part p in parts) Items.Add(p.Label);
            EndUpdate();
            Invalidate();
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Native.DarkScrollbars(this); }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int i = IndexFromPoint(e.Location);
            if (e.Button != MouseButtons.Left || i < 0 || i >= picked.Length) return;
            picked[i] = !picked[i];
            Invalidate(GetItemRectangle(i));
            if (PickedChanged != null) PickedChanged(this, EventArgs.Empty);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int i = IndexFromPoint(e.Location);
            if (i >= 0 && !GetItemRectangle(i).Contains(e.Location)) i = -1;
            if (i == hot) return;
            if (hot >= 0 && hot < Items.Count) Invalidate(GetItemRectangle(hot));
            hot = i;
            if (hot >= 0) Invalidate(GetItemRectangle(hot));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hot >= 0 && hot < Items.Count) Invalidate(GetItemRectangle(hot));
            hot = -1;
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            Graphics g = e.Graphics;
            Rectangle r = e.Bounds;
            using (SolidBrush b = new SolidBrush(BackColor)) g.FillRectangle(b, r);
            if (e.Index < 0 || e.Index >= parts.Count) return;
            bool on = picked[e.Index];
            Rectangle inner = new Rectangle(r.X + Theme.D(4), r.Y + Theme.D(1), r.Width - Theme.D(8), r.Height - Theme.D(2));
            if (on) Theme.FillRound(g, inner, Theme.D(4), Theme.AccentSoft, Theme.AccentSoft);
            else if (e.Index == hot) Theme.FillRound(g, inner, Theme.D(4), Theme.Row, Theme.Row);

            // black-and-white checkbox
            int box = Theme.D(14);
            Rectangle cb = new Rectangle(inner.X + Theme.D(9), inner.Y + (inner.Height - box) / 2, box, box);
            if (on)
            {
                Theme.FillRound(g, cb, Theme.D(3), Theme.Text, Theme.Text);
                float x = cb.X, y = cb.Y, w = cb.Width;
                Theme.Lines(g, Theme.Bg, 1.8f * Theme.S, new PointF(x + w * 0.24f, y + w * 0.52f), new PointF(x + w * 0.43f, y + w * 0.70f), new PointF(x + w * 0.77f, y + w * 0.31f));
            }
            else Theme.FillRound(g, cb, Theme.D(3), Theme.Input, Theme.InputBorder);

            Part part = parts[e.Index];
            const TextFormatFlags line = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            int badgeW = TextRenderer.MeasureText("CH 188", Theme.Caption).Width;
            Rectangle badge = new Rectangle(cb.Right + Theme.D(9), inner.Y, badgeW, inner.Height);
            TextRenderer.DrawText(g, part.ChannelText.ToUpperInvariant(), Theme.Caption, badge, on ? Theme.Accent : Theme.Faint, line | TextFormatFlags.Left);

            // right side: what kind of notes it has, and where its clip comes from
            int right = inner.Right - Theme.D(8);
            string tag = SourceTag != null ? SourceTag(part) : "";
            if (tag.Length > 0)
            {
                Size ts = TextRenderer.MeasureText(tag, Theme.Small);
                Rectangle tr = new Rectangle(right - ts.Width, inner.Y, ts.Width, inner.Height);
                TextRenderer.DrawText(g, tag, Theme.Small, tr, tag == "subclip" ? Theme.Accent : on ? Theme.Danger : Theme.Faint, line | TextFormatFlags.Right);
                right = tr.Left - Theme.D(8);
            }
            string extra = part.Extra;
            if (extra.Length > 0)
            {
                Size es = TextRenderer.MeasureText(extra, Theme.Small);
                int ew = Math.Min(es.Width, Math.Max(0, (right - badge.Right) / 2));
                Rectangle er = new Rectangle(right - ew, inner.Y, ew, inner.Height);
                TextRenderer.DrawText(g, extra, Theme.Small, er, on ? Theme.Dim : Theme.Faint, line | TextFormatFlags.Right);
                right = er.Left - Theme.D(8);
            }
            Rectangle nr = new Rectangle(badge.Right + Theme.D(6), inner.Y, Math.Max(1, right - badge.Right - Theme.D(6)), inner.Height);
            TextRenderer.DrawText(g, part.Name, Theme.Base, nr, on ? Theme.Text : Theme.Dim, line | TextFormatFlags.Left);
        }
    }

    /// <summary>One added effect with only the settings it needs.</summary>
    internal sealed class EffectRow : Panel
    {
        static readonly string[] Curves = { "Linear", "Ease out", "Ease in", "Smooth" };
        static readonly string[] Patterns = { "Notes 2, 4, 6\u2026", "Notes 1, 3, 5\u2026", "Every note" };
        static readonly string[] Axes = { "Horizontal", "Vertical", "Both", "Clockwise", "Counterclockwise" };

        public readonly EffectSpec Spec;
        public event EventHandler RemoveRequested;
        readonly IconBtn remove;
        readonly ToolTip tips;
        readonly Label nameLbl;
        int cursor;

        static int D(double v) { return Theme.D(v); }

        public EffectRow(EffectSpec spec, ToolTip tips)
        {
            Spec = spec;
            this.tips = tips;
            BackColor = Theme.Row;
            DoubleBuffered = true;
            Height = D(36);

            nameLbl = MakeLabel(FxInfo.Name(spec.Type), Theme.Semi, Theme.Text, D(92));
            nameLbl.Left = D(12);
            if (tips != null) tips.SetToolTip(nameLbl, FxInfo.Hint(spec.Type));
            cursor = D(108);

            switch (spec.Type)
            {
                case Fx.Zoom: Range("%", 1, 1000, 5); break;
                case Fx.Rotate: Range("\u00B0", -3600, 3600, 5); break;
                case Fx.Hue: Range("\u00B0", 0, 360, 10); break;
                case Fx.Saturation: Range("%", 0, 400, 10); break;
                case Fx.Contrast: Range("", -100, 100, 5); break;
                case Fx.Blur: Range("", 0, 100, 1); break;
                case Fx.Move:
                    Say("X");
                    Num(spec.A, -200, 200, 5, delegate (double v) { Spec.A = v; });
                    Say("\u2192");
                    Num(spec.B, -200, 200, 5, delegate (double v) { Spec.B = v; });
                    cursor += D(8);
                    Say("Y");
                    Num(spec.C, -200, 200, 5, delegate (double v) { Spec.C = v; });
                    Say("\u2192");
                    Num(spec.D, -200, 200, 5, delegate (double v) { Spec.D = v; });
                    CurveChoice();
                    break;
                case Fx.Fade:
                    Say("In");
                    Num(spec.A, 0, 100, 5, delegate (double v) { Spec.A = v; });
                    Say("%");
                    cursor += D(8);
                    Say("Out");
                    Num(spec.B, 0, 100, 5, delegate (double v) { Spec.B = v; });
                    Say("% of the clip");
                    break;
                case Fx.Flash:
                    Say("Amount");
                    Num(spec.A, 0, 100, 5, delegate (double v) { Spec.A = v; });
                    Say("%");
                    cursor += D(8);
                    Say("Fades over");
                    Num(spec.B, 1, 100, 5, delegate (double v) { Spec.B = v; });
                    Say("% of the note");
                    break;
                case Fx.Flip:
                    {
                        Dropdown axis = Choice(Axes, spec.Axis, D(160), delegate (int v) { Spec.Axis = v; });
                        int x = cursor;
                        Dropdown pattern = Choice(Patterns, spec.Pattern, D(142), delegate (int v) { Spec.Pattern = v; });
                        cursor = x;
                        Label cycle = MakeLabel("4-step cycle, one step per note", Theme.Base, Theme.Dim, D(240));
                        EventHandler sync = delegate
                        {
                            pattern.Visible = Spec.Axis < 3;
                            cycle.Visible = Spec.Axis >= 3;
                        };
                        axis.Changed += sync;
                        sync(null, EventArgs.Empty);
                    }
                    break;
                case Fx.Negative:
                case Fx.Greyscale:
                case Fx.Reverse:
                    Choice(Patterns, spec.Pattern, D(142), delegate (int v) { Spec.Pattern = v; });
                    break;
                case Fx.HueSteps:
                    Num(spec.A, 2, 24, 1, delegate (double v) { Spec.A = v; });
                    Say("steps around the color wheel, one per note");
                    break;
                case Fx.PanCrop:
                    {
                        Btn edit = new Btn("Edit keyframes…", BtnKind.Secondary);
                        edit.SetBounds(cursor, (Height - D(28)) / 2, D(130), D(28));
                        Controls.Add(edit);
                        cursor += D(138);
                        Label count = MakeLabel(KeyCount(), Theme.Base, Theme.Dim, D(110));
                        cursor += D(114);
                        edit.Click += delegate
                        {
                            if (MotionDialog.Edit(FindForm(), Spec, tips)) count.Text = KeyCount();
                        };
                        CurveChoice();
                    }
                    break;
                case Fx.SemiPanCrop:
                    {
                        Btn edit = new Btn("Motion params…", BtnKind.Secondary);
                        edit.SetBounds(cursor, (Height - D(28)) / 2, D(130), D(28));
                        Controls.Add(edit);
                        cursor += D(138);
                        Label summary = MakeLabel(SemiSummary(), Theme.Base, Theme.Dim, D(220));
                        cursor += D(224);
                        edit.Click += delegate
                        {
                            try
                            {
                                if (SemiPanCropDialog.Edit(FindForm(), Spec))
                                    summary.Text = SemiSummary();
                            }
                            catch (Exception ex)
                            {
                                MessageBox.Show(FindForm(),
                                    ex.GetType().Name + ": " + ex.Message + "\n\n" + ex.StackTrace,
                                    "Semi-Manual Pan/Crop", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            }
                        };
                        CurveChoice();
                    }
                    break;
            }

            remove = new IconBtn();
            remove.Size = new Size(D(26), D(26));
            remove.Click += delegate { if (RemoveRequested != null) RemoveRequested(this, EventArgs.Empty); };
            if (tips != null) tips.SetToolTip(remove, "Remove");
            Controls.Add(remove);
        }

        string KeyCount() { return Spec.Keys.Count + (Spec.Keys.Count == 1 ? " keyframe" : " keyframes"); }
        public void RefreshLanguage()
        {
            if (nameLbl != null)
            {
                nameLbl.Text = FxInfo.Name(Spec.Type);
                if (tips != null) tips.SetToolTip(nameLbl, FxInfo.Hint(Spec.Type));
            }
        }

        string SemiSummary()
        {
            Pose a = Spec.Keys.Count > 0 ? Spec.Keys[0].P : new Pose(100, 0, 0, 0);
            Pose b = Spec.Keys.Count > 1 ? Spec.Keys[Spec.Keys.Count - 1].P : a;
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:0}→{1:0}%  rot {2:0}→{3:0}  X {4:0}→{5:0}",
                a.Zoom, b.Zoom, a.Angle, b.Angle, a.X, b.X);
        }


        Label MakeLabel(string text, Font font, Color color, int width)
        {
            Label l = new Label();
            l.AutoSize = false;
            l.UseMnemonic = false;
            l.Font = font;
            l.ForeColor = color;
            l.Text = text;
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.SetBounds(cursor, 0, width, Height);
            Controls.Add(l);
            return l;
        }

        void Say(string text)
        {
            int w = TextRenderer.MeasureText(text, Theme.Base, new Size(1000, 100), TextFormatFlags.NoPadding).Width + D(4);
            MakeLabel(text, Theme.Base, Theme.Dim, w);
            cursor += w + D(4);
        }

        void Num(double v, double min, double max, double step, Action<double> set)
        {
            NumBox n = new NumBox(v, min, max, step, 0);
            n.SetBounds(cursor, (Height - D(28)) / 2, D(56), D(28));
            n.ValueChanged += delegate { set(n.Value); };
            Controls.Add(n);
            cursor += D(56) + D(6);
        }

        Dropdown Choice(string[] items, int value, int width, Action<int> set)
        {
            Dropdown d = new Dropdown(items);
            d.SetValueSilently(value);
            d.SetBounds(cursor, (Height - D(28)) / 2, width, D(28));
            d.Changed += delegate { set(d.Value); };
            Controls.Add(d);
            cursor += width + D(8);
            return d;
        }

        void Range(string unit, double min, double max, double step)
        {
            Num(Spec.A, min, max, step, delegate (double v) { Spec.A = v; });
            Say("\u2192");
            Num(Spec.B, min, max, step, delegate (double v) { Spec.B = v; });
            if (unit.Length > 0) Say(unit);
            CurveChoice();
        }

        void CurveChoice()
        {
            cursor += D(6);
            Choice(Curves, Spec.Curve, D(98), delegate (int v) { Spec.Curve = v; });
            if (tips != null) tips.SetToolTip(Controls[Controls.Count - 1], "How the change is paced across the note.");
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (remove != null) remove.Location = new Point(Width - D(34), (Height - remove.Height) / 2);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent != null ? Parent.BackColor : Theme.Card);
            Theme.FillRound(e.Graphics, ClientRectangle, D(8), Theme.Row, Theme.Row);
        }
    }
}

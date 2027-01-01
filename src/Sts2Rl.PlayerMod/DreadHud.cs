using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireHost.Driver;
using Sts2Rl.Inference;
using Sts2Rl.Inference.SpireNet;
using Sts2Rl.SpireObs;

namespace Sts2AiAutoPlay;

/// <summary>What the player can change about the overlay; kept in the mod's own storage.</summary>
internal sealed class HudSettings
{
    public const int MaxRows = 5;
    public static readonly float[] Scales = { 0.8f, 0.9f, 1.0f, 1.1f, 1.25f, 1.4f, 1.6f };

    public const int MaxLook = 10;

    public bool Collapsed { get; set; }
    /// <summary>Upper right corner of the panel, measured from the upper right corner of the screen; null = where it belongs.</summary>
    public float? Right { get; set; }
    public float? Top { get; set; }
    public int Scale { get; set; } = 2;
    public int Rows { get; set; } = 3;
    public int Speed { get; set; } = HudPreferences.DefaultDelayPresetIndex;
    /// <summary>Seconds full auto leaves a choice outside of fights on the screen; 0 = as fast as in fights.</summary>
    public int Look { get; set; } = 2;
    /// <summary>Frames and percentages on the cards and buttons of the game.</summary>
    public bool Marks { get; set; } = true;
    /// <summary>The next best choices get a small percentage too.</summary>
    public bool Others { get; set; } = true;
    /// <summary>How the win rate would change with each option offered.</summary>
    public bool Forecast { get; set; }
    public bool Details { get; set; }
    /// <summary>After a finished run full auto starts another one like it.</summary>
    public bool NextRun { get; set; }

    public static HudSettings Parse(string? json)
    {
        HudSettings s;
        try { s = JsonSerializer.Deserialize<HudSettings>(json ?? "{}") ?? new HudSettings(); }
        catch (JsonException) { s = new HudSettings(); }
        s.Scale = Math.Clamp(s.Scale, 0, Scales.Length - 1);
        s.Rows = Math.Clamp(s.Rows, 1, MaxRows);
        s.Look = Math.Clamp(s.Look, 0, MaxLook);
        s.Speed = HudPreferences.NormalizeDelayPresetIndex(s.Speed);
        return s;
    }
}

/// <summary>
/// The overlay: a small panel with the win rate, the mode and the best moves, gold frames on the game's own cards and
/// buttons, and, while the panel is folded away, only a button with the win rate in the game's top bar. The look (dark panel, gold
/// trim, ranked rows with bars, framed controls, number in the top bar) follows SpireAdvisor by YuuLuo (MIT).
/// Plain engine nodes only: a mod assembly has no Godot script glue. Everything is moved by <see cref="Tick"/>.
/// </summary>
internal sealed class DreadHud
{
    private static readonly Color Gold = new(0.90f, 0.73f, 0.39f);
    private static readonly Color Cream = new(0.95f, 0.92f, 0.85f);
    private static readonly Color Muted = new(0.63f, 0.63f, 0.62f);
    private static readonly Color Good = new(0.49f, 0.83f, 0.55f);
    private static readonly Color Mid = new(0.96f, 0.77f, 0.36f);
    private static readonly Color Bad = new(0.93f, 0.45f, 0.38f);
    private static readonly Color Teal = new(0.38f, 0.68f, 0.75f);
    private static readonly Color Ink = new(0.075f, 0.062f, 0.040f);
    private static readonly Color Clear = new(0f, 0f, 0f, 0f);

    private const string SettingsFile = "dread_hud.json";
    private const float PanelWidth = 316f;
    private const float LeastShown = 0.01f, LeastMarked = 0.05f;

    private const string IconSliders = "<path d='M4 8h9M19 8h1M4 16h1M11 16h9'/><circle cx='16' cy='8' r='2.6'/><circle cx='8' cy='16' r='2.6'/>";
    private const string IconPower = "<path d='M12 3.5v8'/><path d='M6.8 7a7.6 7.6 0 1 0 10.4 0'/>";
    private const string IconFold = "<path d='M6 15l6-6 6 6'/>";
    private const string IconUnfold = "<path d='M6 9.5l6 6 6-6' stroke-width='3'/>";
    private const string IconBack = "<path d='M14.5 6l-6 6 6 6'/>";

    private readonly Node _parent;
    private readonly ModStorage _storage;
    private readonly HudSettings _set;

    private CanvasLayer _layer = null!;
    private Control _markRoot = null!;
    private PanelContainer _panel = null!;
    private Label _winCaption = null!, _win = null!, _delta = null!, _message = null!, _details = null!, _title = null!;
    private Control _gauge = null!, _main = null!, _options = null!, _rowsBox = null!, _headWin = null!;
    private Panel _gaugeFill = null!;
    private Button _power = null!, _settingsBtn = null!, _foldBtn = null!, _speedBtn = null!;
    private readonly Button[] _modeBtns = new Button[3];
    private readonly List<Row> _rows = new();
    private readonly List<Mark> _marks = new();
    private readonly List<Action> _sync = new();
    private PanelContainer _messageBox = null!;
    private StyleBoxFlat _messageStyle = null!;
    private MarginContainer? _barItem;
    private Button? _barButton;
    private StyleBoxFlat? _barBox;
    private Label? _barValue, _barCaption;
    private float _barGlow;
    private NTopBar? _bar;
    private Font? _body, _bold;

    private string _lang = "";
    private AiModMode _mode = AiModMode.Advisor;
    private float _scale = 1f;
    private bool _visible = true, _inOptions, _preview, _stale;
    private float _winTarget = float.NaN, _winShown = float.NaN, _deltaPoints, _deltaAlpha;
    private bool _rough, _multiplayer;
    private double _clock;      // seconds of shown frames: the same in a slow film as on the screen
    private double _clearAt;
    private string _statusAfterClear = "";
    private bool _dragging;
    private Vector2 _dragOffset;
    private object? _held;
    private Creature? _aim;
    private readonly List<SpireUiAnchor> _anchors = new(), _shownAnchors = new();
    private readonly List<TargetedAction> _targets = new();

    public event Action? ModeCycleRequested;
    public event Action<AiModMode>? ModeSelected;
    public event Action? SpeedCycleRequested;
    public event Action? StepOnceRequested;
    public event Action<int>? ActionSelected;

    public DreadHud(Node parent, ModStorage storage)
    {
        _parent = parent;
        _storage = storage;
        string? json = null;
        try { json = storage.Exists(SettingsFile) ? storage.ReadText(SettingsFile) : null; }
        catch { /* the defaults do */ }
        _set = HudSettings.Parse(json);
        Build();
    }

    public bool IsValid => GodotObject.IsInstanceValid(_layer);
    public int SavedDelayPresetIndex => _set.Speed;

    private HudStrings T => HudLocalization.For(_lang);
    private float S(float v) => MathF.Round(v * _scale);

    // ---------------------------------------------------------------- building

    private void Build()
    {
        if (_layer != null && IsValid)
        {
            ClearBadges();
            _layer.GetParent()?.RemoveChild(_layer);
            _layer.QueueFree();
        }
        _rows.Clear();
        _marks.Clear();
        _sync.Clear();
        _lang = HudLocalization.DetectGameLanguage();
        (_body, _bold) = HudFonts.Get(_lang);
        _scale = HudSettings.Scales[_set.Scale];

        _layer = new CanvasLayer { Name = "DreadHud", Layer = 120, Visible = _visible };
        _parent.AddChild(_layer);
        _markRoot = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        _markRoot.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _layer.AddChild(_markRoot);

        _panel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Stop, CustomMinimumSize = new Vector2(S(PanelWidth), 0) };
        StyleBoxFlat bg = Box(new Color(0.043f, 0.050f, 0.066f, 0.93f), new Color(Gold, 0.46f), 1, 12);
        bg.ShadowColor = new Color(0f, 0f, 0f, 0.5f);
        bg.ShadowSize = (int)S(14);
        Pad(bg, 14, 14, 10, 14);
        _panel.AddThemeStyleboxOverride("panel", bg);
        _panel.GuiInput += OnPanelInput;
        _layer.AddChild(_panel);

        VBoxContainer page = Column(_panel, 10);
        BuildHeader(page);
        _main = Column(page, 10);
        BuildModes(_main);
        _rowsBox = Column(_main, 5);
        for (int i = 0; i < HudSettings.MaxRows; i++)
        {
            _rows.Add(new Row(this, _rowsBox));
        }
        _messageBox = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        _messageStyle = Box(Clear, Clear, 0, 6);
        _messageBox.AddThemeStyleboxOverride("panel", _messageStyle);
        _main.AddChild(_messageBox);
        _message = Text(_messageBox, "", 15, Muted);
        _message.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _message.CustomMinimumSize = new Vector2(S(PanelWidth - 28 - 20), 0);
        _details = Text(_main, "", 14, Muted);
        _details.Visible = false;
        _options = Column(page, 9);
        BuildOptions(_options);

        SetOptions(false);
        ShowMode();
        ShowWin();
        ShowCaption();
        ShowMessage(T.Ui("Waiting"), Muted, boxed: false);
        _panel.Visible = !_set.Collapsed;
        PlacePanel();
    }

    private void BuildHeader(Control page)
    {
        HBoxContainer head = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddThemeConstantOverride("separation", (int)S(8));
        page.AddChild(head);
        _headWin = head;
        _winCaption = Text(head, T.KpiWin, 16, Muted);
        _win = Text(head, "—", 34, Cream, bold: true);
        _delta = Text(head, "", 17, Good, bold: true);
        _title = Text(head, T.Ui("Settings"), 20, Cream, bold: true);
        _title.CustomMinimumSize = new Vector2(0, _win.GetCombinedMinimumSize().Y);
        head.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore });
        HBoxContainer tools = new() { MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        tools.AddThemeConstantOverride("separation", (int)S(2));
        head.AddChild(tools);
        _power = IconButton(tools, IconPower, T.Ui("PowerTip"), () => ModeSelected?.Invoke(_mode == AiModMode.Off ? AiModMode.Advisor : AiModMode.Off));
        _settingsBtn = IconButton(tools, IconSliders, T.Ui("Settings"), () => SetOptions(!_inOptions));
        _foldBtn = IconButton(tools, IconFold, T.Ui("FoldTip"), ToggleCollapse);

        // The line under the number is its gauge.
        _gauge = new Control { CustomMinimumSize = new Vector2(0, S(3)), MouseFilter = Control.MouseFilterEnum.Ignore };
        page.AddChild(_gauge);
        Panel back = Plate(_gauge, new Color(1f, 1f, 1f, 0.10f), 2);
        back.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _gaugeFill = Plate(_gauge, Cream, 2);
    }

    private void BuildModes(Control page)
    {
        HBoxContainer line = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        line.AddThemeConstantOverride("separation", (int)S(6));
        page.AddChild(line);
        PanelContainer well = new() { MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        StyleBoxFlat wellBox = Box(new Color(1f, 1f, 1f, 0.055f), Clear, 0, 8);
        Pad(wellBox, 3, 3, 3, 3);
        well.AddThemeStyleboxOverride("panel", wellBox);
        line.AddChild(well);
        HBoxContainer seg = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        seg.AddThemeConstantOverride("separation", (int)S(3));
        well.AddChild(seg);
        for (int i = 0; i < 3; i++)
        {
            AiModMode mode = (AiModMode)(i + 1);
            Button b = TextButton(seg, T.ModeShort(mode), 16, T.ModeTooltip(mode), () => ModeSelected?.Invoke(mode));
            b.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            b.CustomMinimumSize = new Vector2(0, S(30));
            _modeBtns[i] = b;
        }
        _speedBtn = TextButton(line, "", 16, T.Ui("SpeedTip"), () => SpeedCycleRequested?.Invoke());
        _speedBtn.CustomMinimumSize = new Vector2(S(52), S(36));
        StyleBoxFlat box = Box(new Color(1f, 1f, 1f, 0.055f), Clear, 0, 8);
        _speedBtn.AddThemeStyleboxOverride("normal", box);
        _speedBtn.AddThemeStyleboxOverride("hover", Box(new Color(Gold, 0.18f), Clear, 0, 8));
    }

    private void BuildOptions(Control page)
    {
        Switch(page, T.Ui("NextRun"), () => _set.NextRun, v => _set.NextRun = v);
        Stepper(page, T.Ui("Look"), () => _set.Look == 0 ? T.Ui("LookOff") : string.Format(T.Ui("Seconds"), _set.Look), d => _set.Look = Math.Clamp(_set.Look + d, 0, HudSettings.MaxLook));
        Switch(page, T.Ui("Marks"), () => _set.Marks, v => { _set.Marks = v; RenderMarks(); });
        Switch(page, T.Ui("Others"), () => _set.Others, v => { _set.Others = v; RenderMarks(); });
        Switch(page, T.Ui("Forecast"), () => _set.Forecast, v => { _set.Forecast = v; RenderMarks(); });
        Switch(page, T.Ui("Details"), () => _set.Details, v => _set.Details = v);
        Stepper(page, T.Ui("Rows"), () => _set.Rows.ToString(), d => _set.Rows = Math.Clamp(_set.Rows + d, 1, HudSettings.MaxRows));
        Stepper(page, T.Ui("Size"), () => $"{HudSettings.Scales[_set.Scale] * 100:0}%", d =>
        {
            int to = Math.Clamp(_set.Scale + d, 0, HudSettings.Scales.Length - 1);
            if (to != _set.Scale)
            {
                _set.Scale = to;
                Callable.From(() => { Build(); SetOptions(true); }).CallDeferred();
            }
        });
        Label keys = Text(page, T.Ui("Keys"), 14, Muted);
        keys.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        keys.CustomMinimumSize = new Vector2(S(PanelWidth - 28), 0);
        Label about = Text(page, $"{T.Title} {PlayerAiMod.Version}  ·  SpireNet / SpireAdvisor / sts2-ai", 12, new Color(Muted, 0.75f));
        about.ClipText = true;
        about.CustomMinimumSize = new Vector2(S(PanelWidth - 28), 0);
    }

    private void Switch(Control page, string name, Func<bool> get, Action<bool> set)
    {
        HBoxContainer line = Line(page, name);
        Button b = new() { FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(S(40), S(22)), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter, MouseDefaultCursorShape = Control.CursorShape.PointingHand };
        StyleBoxFlat track = Box(Clear, Clear, 0, 11);
        foreach (string state in new[] { "normal", "hover", "pressed" })
        {
            b.AddThemeStyleboxOverride(state, track);
        }
        Panel knob = Plate(b, Cream, 8);
        knob.Size = new Vector2(S(16), S(16));
        void Show()
        {
            bool on = get();
            track.BgColor = on ? new Color(Gold, 0.85f) : new Color(1f, 1f, 1f, 0.16f);
            knob.Position = new Vector2(on ? S(21) : S(3), S(3));
        }
        b.Pressed += () => { set(!get()); Save(); Show(); };
        line.AddChild(b);
        _sync.Add(Show);
        Show();
    }

    private void Stepper(Control page, string name, Func<string> get, Action<int> step)
    {
        HBoxContainer line = Line(page, name);
        Label value = null!;
        Button less = TextButton(line, "−", 18, "", () => { step(-1); Save(); value.Text = get(); });
        value = Text(line, get(), 16, Cream, bold: true);
        value.HorizontalAlignment = HorizontalAlignment.Center;
        value.CustomMinimumSize = new Vector2(S(50), 0);
        Button more = TextButton(line, "+", 18, "", () => { step(1); Save(); value.Text = get(); });
        foreach (Button b in new[] { less, more })
        {
            b.CustomMinimumSize = new Vector2(S(28), S(24));
            b.AddThemeStyleboxOverride("normal", Box(new Color(1f, 1f, 1f, 0.07f), Clear, 0, 6));
            b.AddThemeStyleboxOverride("hover", Box(new Color(Gold, 0.22f), Clear, 0, 6));
        }
        _sync.Add(() => value.Text = get());
    }

    private HBoxContainer Line(Control page, string name)
    {
        HBoxContainer line = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        line.AddThemeConstantOverride("separation", (int)S(4));
        page.AddChild(line);
        Label l = Text(line, name, 16, Cream);
        l.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        return line;
    }

    // ---------------------------------------------------------------- small parts

    private StyleBoxFlat Box(Color bg, Color border, int width, float radius)
    {
        StyleBoxFlat b = new() { BgColor = bg, BorderColor = border, AntiAliasingSize = 0.8f };
        b.SetBorderWidthAll(width == 0 ? 0 : Math.Max(1, (int)S(width)));
        b.SetCornerRadiusAll((int)S(radius));
        b.CornerDetail = 10;
        return b;
    }

    private void Pad(StyleBoxFlat b, float left, float right, float top, float bottom)
    {
        b.ContentMarginLeft = S(left);
        b.ContentMarginRight = S(right);
        b.ContentMarginTop = S(top);
        b.ContentMarginBottom = S(bottom);
    }

    private VBoxContainer Column(Control parent, float gap)
    {
        VBoxContainer c = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        c.AddThemeConstantOverride("separation", (int)S(gap));
        parent.AddChild(c);
        return c;
    }

    private Panel Plate(Control parent, Color color, float radius)
    {
        Panel p = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        p.AddThemeStyleboxOverride("panel", Box(color, Clear, 0, radius));
        parent.AddChild(p);
        return p;
    }

    private Label Text(Control parent, string text, float size, Color color, bool bold = false)
    {
        Label l = new() { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore, VerticalAlignment = VerticalAlignment.Center };
        Font? font = bold ? _bold ?? _body : _body;
        if (font != null)
        {
            l.AddThemeFontOverride("font", font);
        }
        l.AddThemeFontSizeOverride("font_size", (int)S(size));
        l.AddThemeColorOverride("font_color", color);
        parent.AddChild(l);
        return l;
    }

    private Button TextButton(Control parent, string text, float size, string tip, Action pressed)
    {
        Button b = new() { Text = text, FocusMode = Control.FocusModeEnum.None, TooltipText = tip, MouseDefaultCursorShape = Control.CursorShape.PointingHand };
        if ((_bold ?? _body) is { } font)
        {
            b.AddThemeFontOverride("font", font);
        }
        b.AddThemeFontSizeOverride("font_size", (int)S(size));
        foreach (string state in new[] { "normal", "disabled" })
        {
            b.AddThemeStyleboxOverride(state, Box(Clear, Clear, 0, 6));
        }
        b.AddThemeStyleboxOverride("hover", Box(new Color(1f, 1f, 1f, 0.07f), Clear, 0, 6));
        b.AddThemeStyleboxOverride("pressed", Box(new Color(Gold, 0.30f), Clear, 0, 6));
        b.AddThemeColorOverride("font_color", Muted);
        b.AddThemeColorOverride("font_hover_color", Cream);
        b.AddThemeColorOverride("font_pressed_color", Cream);
        b.Pressed += pressed;
        parent.AddChild(b);
        return b;
    }

    private Button IconButton(Control parent, string svg, string tip, Action pressed)
    {
        Button b = TextButton(parent, "", 14, tip, pressed);
        b.CustomMinimumSize = new Vector2(S(28), S(28));
        TextureRect icon = new()
        {
            Texture = HudFonts.Icon(svg),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            TextureFilter = CanvasItem.TextureFilterEnum.LinearWithMipmaps,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Modulate = Muted,
            Position = new Vector2(S(4), S(4)),
            Size = new Vector2(S(20), S(20)),
        };
        b.AddChild(icon);
        b.MouseEntered += () => icon.Modulate = Cream;
        b.MouseExited += () => icon.Modulate = b.HasMeta("lit") ? Gold : Muted;
        return b;
    }

    private static void Light(Button b, bool on)
    {
        if (on) { b.SetMeta("lit", true); }
        else if (b.HasMeta("lit")) { b.RemoveMeta("lit"); }
        ((TextureRect)b.GetChild(0)).Modulate = on ? Gold : Muted;
    }

    /// <summary>One move: its share of the probability is the bar behind the name. A click plays it.</summary>
    private sealed class Row
    {
        private readonly DreadHud _hud;
        public readonly Button Root;
        private readonly Panel _fill;
        private readonly Label _name, _percent;
        private readonly StyleBoxFlat _box, _hover, _fillBox;
        private int _action = -1;
        private float _share, _shown;

        public Row(DreadHud hud, Control parent)
        {
            _hud = hud;
            Root = new Button { FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(0, hud.S(34)), MouseDefaultCursorShape = Control.CursorShape.PointingHand, Visible = false };
            _box = hud.Box(new Color(1f, 1f, 1f, 0.045f), Clear, 1, 7);
            _hover = hud.Box(new Color(1f, 1f, 1f, 0.09f), new Color(Gold, 0.75f), 1, 7);
            foreach (string s in new[] { "normal", "disabled" }) { Root.AddThemeStyleboxOverride(s, _box); }
            foreach (string s in new[] { "hover", "pressed" }) { Root.AddThemeStyleboxOverride(s, _hover); }
            Root.Pressed += () => { if (_action >= 0) { _hud.ActionSelected?.Invoke(_action); } };
            parent.AddChild(Root);
            _fill = hud.Plate(Root, Teal, 6);
            _fillBox = (StyleBoxFlat)_fill.GetThemeStylebox("panel");
            HBoxContainer line = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
            line.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            line.OffsetLeft = hud.S(11);
            line.OffsetRight = -hud.S(11);
            Root.AddChild(line);
            _name = hud.Text(line, "", 17, Cream);
            _name.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _name.ClipText = true;
            _name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            _percent = hud.Text(line, "", 17, Cream, bold: true);
        }

        public void Show(int action, string name, float probability, bool best, string percent)
        {
            if (_action < 0 || !Root.Visible)
            {
                _shown = 0f;
            }
            _action = action;
            _share = Math.Clamp(probability, 0f, 1f);
            _name.Text = name;
            _percent.Text = percent;
            _box.BorderColor = best ? new Color(Gold, 0.62f) : Clear;
            _fillBox.BgColor = best ? new Color(Gold, 0.24f) : new Color(Teal, 0.20f);
            Color ink = best ? new Color(1f, 0.90f, 0.66f) : new Color(Cream, 0.86f);
            _name.AddThemeColorOverride("font_color", ink);
            _percent.AddThemeColorOverride("font_color", ink);
            Root.Visible = true;
        }

        public void Hide()
        {
            _action = -1;
            Root.Visible = false;
        }

        public void Enable(bool on)
        {
            Root.Disabled = !on;
            Root.MouseDefaultCursorShape = on ? Control.CursorShape.PointingHand : Control.CursorShape.Arrow;
        }

        public void Tick(float k)
        {
            _shown += (_share - _shown) * k;
            float inset = _hud.S(1);
            float width = (Root.Size.X - 2 * inset) * _shown;
            _fill.Visible = width >= 1.5f;
            _fill.Position = new Vector2(inset, inset);
            _fill.Size = new Vector2(width, Root.Size.Y - 2 * inset);
        }
    }

    // ---------------------------------------------------------------- what the mod tells the overlay

    public bool StartsNextRun => _set.NextRun;
    public int LookSeconds => _set.Look;

    public void SaveDelayPresetIndex(int index)
    {
        _set.Speed = HudPreferences.NormalizeDelayPresetIndex(index);
        ShowMode();
        Save();
    }

    public void SetVisible(bool visible)
    {
        if (!IsValid || _visible == visible)
        {
            return;
        }
        _visible = visible;
        _layer.Visible = visible;
        if (!visible)
        {
            _dragging = false;
            ClearBadges();
            HideBarItem();
        }
    }

    public void UpdateHeader(AiModMode mode, float delaySec, string status)
    {
        if (!IsValid)
        {
            return;
        }
        if (mode != _mode)
        {
            _mode = mode;
            ShowMode();
            RenderMarks();
        }
        if (status.Contains("err", StringComparison.OrdinalIgnoreCase) || status.Contains("Missing", StringComparison.Ordinal))
        {
            ShowMessage(status, Bad, boxed: true);
        }
    }

    public void UpdateSpireNetRecommendations(Decision decision, SpireNetPrediction pred, int totalFloor, int playerMaxHp, int playerCount,
        double inferMs, string modelTag, string alertBanner, bool showFloatingBadges, bool alertIsError = true, int localSeat = -1,
        ulong stateKey = 0, IReadOnlyDictionary<int, WinForecast>? forecast = null, bool preview = false, bool previewAllowsStep = false)
    {
        if (!IsValid)
        {
            return;
        }
        bool canPlay = !preview || previewAllowsStep;
        _preview = preview;
        _stale = false;
        _clearAt = 0;
        if (float.IsFinite(pred.WinProbability))
        {
            SetWin(Math.Clamp(pred.WinProbability, 0f, 1f), preview);
        }

        List<int> order = Enumerable.Range(0, Math.Min(pred.Probabilities.Length, decision.Actions.Count))
            .Where(i => i == pred.BestAction || pred.Probabilities[i] >= LeastShown)
            .OrderByDescending(i => i == pred.BestAction ? 2f : pred.Probabilities[i]).Take(_set.Rows).ToList();
        for (int i = 0; i < _rows.Count; i++)
        {
            if (i >= order.Count)
            {
                _rows[i].Hide();
                continue;
            }
            int a = order[i];
            string percent = Percent(pred.Probabilities[a]);
            if (_set.Forecast && forecast != null && forecast.TryGetValue(a, out WinForecast f) && float.IsFinite(f.Points))
            {
                percent = $"{Signed(f.Points)}   {percent}";
            }
            _rows[i].Show(a, Name(decision, a), pred.Probabilities[a], a == pred.BestAction || (i == 0 && pred.BestAction < 0), percent);
            _rows[i].Enable(canPlay);
        }
        _rowsBox.Modulate = new Color(1f, 1f, 1f, canPlay ? 1f : 0.55f);
        _rowsBox.Visible = order.Count > 0;

        string wait = canPlay ? "" : T.StatusTeammateActing;
        if (wait.Length > 0 || alertBanner.Length > 0)
        {
            bool error = alertBanner.Length > 0 && alertIsError;
            ShowMessage(string.Join("\n", new[] { wait, alertBanner }.Where(t => t.Length > 0)), error ? Bad : Mid, boxed: true);
        }
        else
        {
            _messageBox.Visible = false;
        }
        ShowDetails(decision, pred, playerMaxHp, inferMs);

        _anchors.Clear();
        _targets.Clear();
        _aim = null;
        if (showFloatingBadges)
        {
            int seat = localSeat >= 0 ? localSeat : decision.ActingSeat;
            _anchors.AddRange(SpireUiAnchors.Collect(decision, pred.Probabilities, pred.BestAction, seat, forecast));
            _targets.AddRange(SpireUiAnchors.CollectTargeted(decision, pred.Probabilities, seat, forecast));
            _aim = AimOf(decision, pred.BestAction);
        }
        RenderMarks();
    }

    /// <summary>The screen is moving on: the last advice stays, greyed out, for a moment.</summary>
    public void SetDecisionTransition(string status)
    {
        if (!IsValid)
        {
            return;
        }
        _anchors.Clear();
        _aim = null;
        RenderMarks();
        Fade(status);
    }

    public void ClearRecommendations(string status)
    {
        if (!IsValid)
        {
            return;
        }
        ClearBadges();
        if (_mode == AiModMode.Off || !_rowsBox.Visible)
        {
            Empty(status);
        }
        else
        {
            Fade(status);
        }
    }

    public void ResetEvaluation()
    {
        _winTarget = _winShown = float.NaN;
        _deltaAlpha = 0f;
        if (IsValid)
        {
            ShowWin();
        }
    }

    public void ResetWinDelta() => _deltaAlpha = 0f;

    /// <summary>The networks trained in Dread only: elsewhere the win rate is marked as a rough figure.</summary>
    public void SetRoughWin(bool rough, bool multiplayer)
    {
        if ((_rough != rough || _multiplayer != multiplayer) && IsValid)
        {
            _rough = rough;
            _multiplayer = multiplayer;
            ShowCaption();
        }
    }

    public void ToggleCollapse()
    {
        if (!IsValid)
        {
            return;
        }
        _set.Collapsed = !_set.Collapsed;
        _panel.Visible = !_set.Collapsed;
        if (_set.Collapsed)
        {
            SetOptions(false);
            _barGlow = 1f;
        }
        else
        {
            PlacePanel();
        }
        Save();
    }

    // ---------------------------------------------------------------- showing it

    private void SetWin(float win, bool preview)
    {
        if (!preview && float.IsFinite(_winTarget) && MathF.Abs(win - _winTarget) >= 0.005f)
        {
            _deltaPoints = (win - _winTarget) * 100f;
            _deltaAlpha = 2.2f; // seconds it stays, the last of them fading
        }
        _winTarget = win;
        if (!float.IsFinite(_winShown))
        {
            _winShown = win;
        }
    }

    private void ShowCaption()
    {
        string caption = _rough ? T.Ui("WinRough") : T.KpiWin, tip = !_rough ? "" : T.Ui(_multiplayer ? "WinRoughMultiTip" : "WinRoughTip");
        _winCaption.Text = caption;
        _winCaption.AddThemeFontSizeOverride("font_size", (int)S(_rough ? 13 : 16));
        _winCaption.AddThemeConstantOverride("line_spacing", 0);
        foreach (Label l in new[] { _winCaption, _win })
        {
            l.TooltipText = tip;
            l.MouseFilter = _rough ? Control.MouseFilterEnum.Pass : Control.MouseFilterEnum.Ignore;
        }
        if (_barItem != null && GodotObject.IsInstanceValid(_barItem))
        {
            bool off = _mode == AiModMode.Off;
            _barCaption!.Text = off ? T.StatusPaused : caption.Replace("\n", _lang is "zhs" or "zht" or "jpn" ? "" : " ");
            _barCaption.AddThemeColorOverride("font_color", off ? Muted : Cream);
            _barValue!.Visible = !off;
            _barButton!.TooltipText = _rough && !off ? $"{T.Ui("UnfoldTip")}\n{tip}" : T.Ui("UnfoldTip");
        }
    }

    private static Color WinColor(float p) => p >= 0.6f ? Good : p >= 0.3f ? Mid : Bad;

    private static string Percent(float p) => $"{MathF.Round(Math.Clamp(p, 0f, 1f) * 100f):0}%";

    private static string Signed(float points) => (points >= 0 ? "+" : "−") + MathF.Abs(points).ToString("0.0");

    private void ShowWin()
    {
        bool known = float.IsFinite(_winShown);
        string text = known ? $"{_winShown * 100f:0.0}%" : "—";
        Color color = known ? WinColor(_winShown) : Muted;
        if (_win.Text != text)
        {
            _win.Text = text;
            _win.AddThemeColorOverride("font_color", color);
            ((StyleBoxFlat)_gaugeFill.GetThemeStylebox("panel")).BgColor = color;
        }
        _gaugeFill.Size = new Vector2(known ? _gauge.Size.X * _winShown : 0f, _gauge.Size.Y);
        bool delta = _deltaAlpha > 0f && !_inOptions && _mode != AiModMode.Off;
        _delta.Visible = delta;
        if (delta)
        {
            _delta.Text = Signed(_deltaPoints);
            Color c = _deltaPoints >= 0 ? Good : Bad;
            _delta.AddThemeColorOverride("font_color", new Color(c, MathF.Min(1f, _deltaAlpha)));
        }
        if (_barValue != null && GodotObject.IsInstanceValid(_barValue) && _barValue.Text != text)
        {
            _barValue.Text = text;
            _barValue.AddThemeColorOverride("font_color", color);
        }
    }

    private void ShowMode()
    {
        for (int i = 0; i < 3; i++)
        {
            bool on = (int)_mode == i + 1;
            Button b = _modeBtns[i];
            StyleBoxFlat box = Box(on ? new Color(Gold, 0.92f) : Clear, Clear, 0, 6);
            b.AddThemeStyleboxOverride("normal", box);
            b.AddThemeStyleboxOverride("hover", on ? box : Box(new Color(1f, 1f, 1f, 0.07f), Clear, 0, 6));
            b.AddThemeColorOverride("font_color", on ? Ink : Muted);
            b.AddThemeColorOverride("font_hover_color", on ? Ink : Cream);
        }
        _speedBtn.Visible = _mode is AiModMode.AutoCombat or AiModMode.AutoFullRun;
        _speedBtn.Text = T.Ui("Speed" + _set.Speed);
        Light(_power, _mode != AiModMode.Off);
        ShowHeader();
        ShowCaption();
    }

    private void SetOptions(bool on)
    {
        _inOptions = on;
        _options.Visible = on;
        ShowHeader();
        Light(_settingsBtn, on);
        foreach (Action a in _sync)
        {
            a();
        }
        _panel.ResetSize();
    }

    /// <summary>Win rate and advice, or the settings, or just the word that the AI is off.</summary>
    private void ShowHeader()
    {
        bool off = _mode == AiModMode.Off;
        _main.Visible = !_inOptions && !off;
        _winCaption.Visible = _win.Visible = !_inOptions && !off;
        _title.Visible = _inOptions || off;
        _title.Text = _inOptions ? T.Ui("Settings") : T.StatusPaused;
        _title.AddThemeColorOverride("font_color", _inOptions ? Cream : Muted);
        _gauge.Visible = _inOptions || !off;
        _gaugeFill.Visible = !_inOptions;
        _delta.Visible = false;
    }

    private void ShowMessage(string text, Color color, bool boxed)
    {
        _message.Text = text;
        _message.AddThemeColorOverride("font_color", color);
        _messageStyle.BgColor = boxed ? new Color(color, 0.13f) : Clear;
        Pad(_messageStyle, boxed ? 10 : 2, boxed ? 10 : 2, boxed ? 7 : 0, boxed ? 7 : 0);
        _messageBox.Visible = text.Length > 0;
    }

    private void ShowDetails(Decision decision, SpireNetPrediction pred, int maxHp, double ms)
    {
        List<string> parts = new();
        if (_set.Details)
        {
            if (decision.Kind == DecisionKind.Combat && maxHp > 0 && float.IsFinite(pred.PredictedPostHpRatio))
            {
                parts.Add(string.Format(T.Ui("DetailHp"), Math.Clamp(pred.PredictedPostHpRatio, 0f, 1f) * maxHp));
            }
            if (float.IsFinite(pred.PredictedRemainingFloors))
            {
                parts.Add(string.Format(T.Ui("DetailFloors"), MathF.Max(0f, pred.PredictedRemainingFloors)));
            }
            if (ms > 0)
            {
                parts.Add($"{ms:0} ms");
            }
        }
        if (parts.Count > 0)
        {
            _details.Text = string.Join("  ·  ", parts);
        }
        _details.Visible = _set.Details && _details.Text.Length > 0;
    }

    private void Fade(string status)
    {
        _stale = true;
        _statusAfterClear = status;
        if (_clearAt == 0)
        {
            _clearAt = _clock + 1.5;
        }
        foreach (Row r in _rows)
        {
            r.Enable(false);
        }
    }

    private void Empty(string status)
    {
        _stale = false;
        _clearAt = 0;
        foreach (Row r in _rows)
        {
            r.Hide();
        }
        _rowsBox.Visible = false;
        _details.Visible = false;
        ShowMessage(status, Muted, boxed: false);
    }

    /// <summary>"打出 痛殴 -> 女王" becomes "打出 痛殴 → 女王"; a card or potion for oneself needs no target.</summary>
    private string Name(Decision decision, int action)
    {
        string name = Labels.Of(decision, action);
        string self = T.ActionLabel("TargetSelf");
        if (self.Length > 0 && name.EndsWith(self, StringComparison.Ordinal))
        {
            name = name[..^self.Length];
        }
        return name.Replace(" -> ", " → ");
    }

    // ---------------------------------------------------------------- frames and numbers on the game's own controls

    private sealed class Mark
    {
        public Panel Frame = null!;
        public StyleBoxFlat Border = null!, Pill = null!;
        public PanelContainer Badge = null!;
        public Label Label = null!;
        public string Look = "";
    }

    /// <summary>The enemy the best move is aimed at, when there is a choice.</summary>
    private static Creature? AimOf(Decision decision, int best)
    {
        if (best < 0 || best >= decision.Actions.Count || decision.Kind != DecisionKind.Combat)
        {
            return null;
        }
        LegalAction a = decision.Actions[best];
        if (a.Target.Kind != RefKind.Creature || a.Target.Creature is not { IsPlayer: false } target)
        {
            return null;
        }
        int alive = CombatManager.Instance?.DebugOnlyGetState()?.Enemies.Count(e => e.IsAlive) ?? 0;
        return alive > 1 ? target : null;
    }

    private bool Auto => _mode is AiModMode.AutoCombat or AiModMode.AutoFullRun;

    private void RenderMarks()
    {
        _shownAnchors.Clear();
        if (_set.Marks && _mode != AiModMode.Off)
        {
            IEnumerable<SpireUiAnchor> all = _held == null ? _anchors : _anchors.Concat(SpireUiAnchors.ForTargets(_targets, _held));
            _shownAnchors.AddRange(all.Where(a => a.IsTop || (_set.Others && !Auto && a.Probability >= LeastMarked)
                || (_set.Forecast && a.Forecast != null)));
        }
        while (_marks.Count < _shownAnchors.Count + 1)
        {
            _marks.Add(NewMark());
        }
        for (int i = 0; i < _shownAnchors.Count; i++)
        {
            SpireUiAnchor a = _shownAnchors[i];
            string text = a.Probability >= LeastShown || a.IsTop ? Percent(a.Probability) : "";
            if (_set.Forecast && a.Forecast is { } f && float.IsFinite(f.Points))
            {
                text = text.Length > 0 ? $"{text}  {Signed(f.Points)}" : Signed(f.Points);
            }
            Dress(_marks[i], text, a.Discard ? "discard" : a.IsTop ? "best" : "other");
        }
        PlaceMarks();
    }

    private Mark NewMark()
    {
        Mark m = new() { Border = Box(Clear, Gold, 3, 14), Pill = Box(Gold, Clear, 0, 7) };
        m.Border.ShadowSize = (int)S(12);
        m.Border.DrawCenter = false;
        m.Frame = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        m.Frame.AddThemeStyleboxOverride("panel", m.Border);
        _markRoot.AddChild(m.Frame);
        Pad(m.Pill, 8, 8, 1, 1);
        m.Badge = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        m.Badge.AddThemeStyleboxOverride("panel", m.Pill);
        _markRoot.AddChild(m.Badge);
        m.Label = Text(m.Badge, "", 17, Ink, bold: true);
        return m;
    }

    private void Dress(Mark m, string text, string look)
    {
        m.Label.Text = text;
        if (m.Look == look)
        {
            return;
        }
        m.Look = look;
        Color c = look is "discard" or "aim" ? Bad : Gold;
        bool strong = look != "other";
        m.Border.BorderColor = c;
        m.Border.ShadowColor = new Color(c, 0.34f);
        m.Pill.BgColor = strong ? c : new Color(0.05f, 0.06f, 0.08f, 0.86f);
        m.Pill.BorderColor = strong ? Clear : new Color(Teal, 0.55f);
        m.Pill.SetBorderWidthAll(strong ? 0 : Math.Max(1, (int)S(1)));
        m.Label.AddThemeColorOverride("font_color", strong ? Ink : Cream);
        m.Label.AddThemeFontSizeOverride("font_size", (int)S(strong ? 18 : 15));
    }

    private void PlaceMarks()
    {
        Vector2 screen = ScreenSize();
        Rect2 view = new(Vector2.Zero, screen);
        float pulse = 0.5f + 0.5f * MathF.Sin((float)(_clock % 1000.0) * 4.2f);
        float dim = _preview ? 0.5f : 1f;
        for (int i = 0; i < _marks.Count; i++)
        {
            Mark m = _marks[i];
            if (i == _shownAnchors.Count)
            {
                PlaceAim(m, screen);
                continue;
            }
            if (i > _shownAnchors.Count || !GodotObject.IsInstanceValid(m.Frame)
                || !SpireUiAnchors.TryLocate(_shownAnchors[i], view, out Rect2 rect, out float areaTop))
            {
                HideMark(m);
                continue;
            }
            SpireUiAnchor a = _shownAnchors[i];
            if (a.IsTop && !a.Target)
            {
                PlaceFrame(m, a, rect, pulse, dim);
            }
            else
            {
                HideFrame(m);
            }
            m.Badge.Visible = m.Label.Text.Length > 0;
            m.Badge.Modulate = new Color(1f, 1f, 1f, dim);
            m.Badge.ResetSize();
            Vector2 size = m.Badge.Size;
            bool wide = rect.Size.X > 2.6f * rect.Size.Y;
            Vector2 at;
            if (a.Target)
            {
                at = new Vector2(rect.GetCenter().X - size.X / 2f, rect.Position.Y + S(4));
            }
            else if (a.Below)
            {
                at = new Vector2(rect.GetCenter().X - size.X / 2f, rect.End.Y + S(4));
            }
            else if (wide || a.PreferLeft)
            {
                at = new Vector2(rect.End.X - size.X - S(12), rect.GetCenter().Y - size.Y / 2f);
            }
            else
            {
                Transform2D t = a.Control.GetGlobalTransformWithCanvas();
                Vector2 top = t * new Vector2(a.Control.Size.X / 2f, 0f);
                Vector2 up = (t.BasisXform(Vector2.Up)).Normalized();
                at = top + up * (S(9) + size.Y / 2f) - size / 2f;
            }
            at.X = Math.Clamp(at.X, S(4), MathF.Max(S(4), screen.X - size.X - S(4)));
            at.Y = Math.Clamp(at.Y, MathF.Max(S(4), areaTop), MathF.Max(S(4), screen.Y - size.Y - S(4)));
            m.Badge.Position = at;
        }
    }

    private void PlaceFrame(Mark m, in SpireUiAnchor a, Rect2 rect, float pulse, float alpha)
    {
        // Cards in the hand overlap, so their frame lives on the card itself and the cards above cover it as well.
        NHandCardHolder? holder = a.Control.GetParent() as NHandCardHolder;
        Node home = holder ?? (Node)_markRoot;
        if (m.Frame.GetParent() != home)
        {
            m.Frame.GetParent()?.RemoveChild(m.Frame);
            home.AddChild(m.Frame);
        }
        else if (holder != null && m.Frame.GetIndex() != holder.GetChildCount() - 1)
        {
            holder.MoveChild(m.Frame, -1);
        }
        bool round = a.Control is NMapPoint or NPotionHolder;
        Vector2 size = holder != null ? a.Control.Size : rect.Size;
        // A playable card in the hand has a glow of its own; the frame runs around it.
        Vector2 pad = Vector2.One * (round ? S(8) : holder != null ? S(15) : S(5));
        if (round)
        {
            float d = MathF.Max(size.X, size.Y);
            pad += (new Vector2(d, d) - size) / 2f;
        }
        float rotation = holder != null ? 0f : a.Control.GetGlobalTransform().Rotation;
        m.Frame.Rotation = rotation;
        m.Frame.Position = (holder != null ? a.Control.Position : rect.Position) - pad.Rotated(rotation);
        m.Frame.Size = size + pad * 2f;
        m.Border.SetCornerRadiusAll(round ? 999 : (int)S(holder != null ? 30 : 14));
        m.Border.SetBorderWidthAll((int)S(holder != null ? 10 : 4));
        m.Border.ShadowSize = (int)S(holder != null ? 34 : 16);
        m.Border.ShadowColor = new Color(m.Border.BorderColor, 0.22f + 0.4f * pulse); // it breathes, the line itself stays solid
        m.Frame.Modulate = new Color(1f, 1f, 1f, alpha);
        m.Frame.Visible = true;
    }

    private void PlaceAim(Mark m, Vector2 screen)
    {
        HideFrame(m);
        Control? hitbox = _aim != null && _set.Marks && _held == null && NCombatRoom.Instance is { } room && GodotObject.IsInstanceValid(room)
            ? room.GetCreatureNode(_aim)?.Hitbox : null;
        if (hitbox == null || !GodotObject.IsInstanceValid(hitbox) || !hitbox.IsVisibleInTree())
        {
            m.Badge.Visible = false;
            return;
        }
        Dress(m, T.Ui("Target"), "aim");
        m.Badge.ResetSize();
        Rect2 r = hitbox.GetGlobalRect();
        m.Badge.Modulate = new Color(1f, 1f, 1f, _preview ? 0.5f : 1f);
        m.Badge.Position = new Vector2(
            Math.Clamp(r.GetCenter().X - m.Badge.Size.X / 2f, S(4), screen.X - m.Badge.Size.X - S(4)), r.Position.Y + S(6));
        m.Badge.Visible = true;
    }

    private void HideFrame(Mark m)
    {
        if (!GodotObject.IsInstanceValid(m.Frame) || m.Frame.IsQueuedForDeletion())
        {
            // It went away together with the card it sat on.
            m.Frame = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore };
            m.Frame.AddThemeStyleboxOverride("panel", m.Border);
            _markRoot.AddChild(m.Frame);
        }
        m.Frame.Visible = false;
        if (m.Frame.GetParent() != _markRoot)
        {
            m.Frame.GetParent()?.RemoveChild(m.Frame);
            _markRoot.AddChild(m.Frame);
        }
    }

    private void HideMark(Mark m)
    {
        HideFrame(m);
        m.Badge.Visible = false;
    }

    public void ClearBadges()
    {
        if (!IsValid)
        {
            return;
        }
        _anchors.Clear();
        _shownAnchors.Clear();
        _targets.Clear();
        _held = null;
        _aim = null;
        foreach (Mark m in _marks)
        {
            HideMark(m);
        }
    }

    // ---------------------------------------------------------------- the button in the game's top bar (panel folded)

    private void TickBarItem(float dt)
    {
        NTopBar? bar = _set.Collapsed ? NRun.Instance?.GlobalUi?.TopBar : null;
        if (bar == null || !GodotObject.IsInstanceValid(bar))
        {
            HideBarItem();
            return;
        }
        if (_bar != bar || _barItem == null || !GodotObject.IsInstanceValid(_barItem))
        {
            _bar = bar;
            AttachBarItem(bar);
        }
        if (_barItem == null || !GodotObject.IsInstanceValid(_barItem))
        {
            return;
        }
        _barItem.Visible = true;
        if (_barGlow > 0f)
        {
            // Lights up once after folding, to show where the panel went.
            _barGlow = MathF.Max(0f, _barGlow - dt / 1.6f);
            _barBox!.ShadowColor = new Color(0f, 0f, 0f, 0.45f).Lerp(new Color(Gold, 0.9f), _barGlow);
            _barBox.ShadowSize = 5 + (int)MathF.Round(13f * _barGlow);
        }
    }

    private void HideBarItem()
    {
        if (_barItem != null && GodotObject.IsInstanceValid(_barItem))
        {
            _barItem.Visible = false;
        }
    }

    /// <summary>A button in the panel's own look, so that it does not pass for one more figure of the top bar.</summary>
    private void AttachBarItem(NTopBar bar)
    {
        Container? right = bar.RightContainer;
        if (right == null || !GodotObject.IsInstanceValid(right))
        {
            return;
        }
        Control? timer = bar.Timer;
        Font? number = timer != null && GodotObject.IsInstanceValid(timer) ? timer.GetNodeOrNull<Label>("TimerLabel")?.GetThemeFont("font") : null;
        _barItem = Margins(6, 14, 13, 13);
        _barItem.CustomMinimumSize = new Vector2(0, 80);

        _barButton = new Button { FocusMode = Control.FocusModeEnum.None, MouseDefaultCursorShape = Control.CursorShape.PointingHand };
        _barBox = BarBox(new Color(0.043f, 0.050f, 0.066f, 0.95f), new Color(Gold, 0.85f), new Color(0f, 0f, 0f, 0.45f), 5);
        Color bright = new(1f, 0.86f, 0.55f);
        _barButton.AddThemeStyleboxOverride("normal", _barBox);
        _barButton.AddThemeStyleboxOverride("hover", BarBox(new Color(0.19f, 0.155f, 0.085f, 0.98f), bright, new Color(Gold, 0.5f), 10));
        _barButton.AddThemeStyleboxOverride("pressed", BarBox(new Color(0.30f, 0.24f, 0.13f, 1f), bright, new Color(Gold, 0.3f), 5));
        _barButton.Pressed += ToggleCollapse;
        _barItem.AddChild(_barButton);

        MarginContainer inside = Margins(16, 10, 0, 0);
        _barItem.AddChild(inside);
        HBoxContainer line = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        line.AddThemeConstantOverride("separation", 9);
        inside.AddChild(line);
        _barCaption = BarText(line, T.KpiWin, _bold ?? _body, 24, Cream);
        _barValue = BarText(line, _win.Text, number ?? _bold ?? _body, 32, _win.GetThemeColor("font_color"));
        _barValue.CustomMinimumSize = new Vector2(84, 0);
        PanelContainer chip = new() { MouseFilter = Control.MouseFilterEnum.Ignore, CustomMinimumSize = new Vector2(32, 32), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        StyleBoxFlat gold = new() { BgColor = new Color(Gold, 0.95f), AntiAliasingSize = 0.8f, CornerDetail = 10 };
        gold.SetCornerRadiusAll(8);
        gold.SetContentMarginAll(4);
        chip.AddThemeStyleboxOverride("panel", gold);
        chip.AddChild(new TextureRect
        {
            Texture = HudFonts.Icon(IconUnfold),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            TextureFilter = CanvasItem.TextureFilterEnum.LinearWithMipmaps,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Modulate = Ink,
        });
        line.AddChild(chip);
        _barButton.MouseEntered += () => gold.BgColor = bright;
        _barButton.MouseExited += () => gold.BgColor = new Color(Gold, 0.95f);

        right.AddChild(_barItem);
        ShowCaption();
        if (timer != null && GodotObject.IsInstanceValid(timer) && timer.GetParent() == right)
        {
            right.MoveChild(_barItem, timer.GetIndex());
        }
        else
        {
            right.MoveChild(_barItem, 0);
        }
    }

    // The top bar keeps its own size whatever size the panel is set to.
    private static StyleBoxFlat BarBox(Color bg, Color border, Color shadow, int glow)
    {
        StyleBoxFlat b = new() { BgColor = bg, BorderColor = border, ShadowColor = shadow, ShadowSize = glow, AntiAliasingSize = 0.8f, CornerDetail = 10 };
        b.SetBorderWidthAll(2);
        b.SetCornerRadiusAll(12);
        return b;
    }

    private static MarginContainer Margins(int left, int right, int top, int bottom)
    {
        MarginContainer m = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        m.AddThemeConstantOverride("margin_left", left);
        m.AddThemeConstantOverride("margin_right", right);
        m.AddThemeConstantOverride("margin_top", top);
        m.AddThemeConstantOverride("margin_bottom", bottom);
        return m;
    }

    private static Label BarText(Control parent, string text, Font? font, int size, Color color)
    {
        Label l = new() { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore, VerticalAlignment = VerticalAlignment.Center, SizeFlagsVertical = Control.SizeFlags.Fill };
        if (font != null)
        {
            l.AddThemeFontOverride("font", font);
        }
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", color);
        parent.AddChild(l);
        return l;
    }

    // ---------------------------------------------------------------- every frame

    public void Tick()
    {
        if (!IsValid || !_visible)
        {
            return;
        }
        if (HudLocalization.DetectGameLanguage() != _lang)
        {
            if (_barItem != null && GodotObject.IsInstanceValid(_barItem))
            {
                _barItem.QueueFree();
                _barItem = null;
            }
            Build();
        }
        float dt = Math.Clamp((float)_panel.GetProcessDeltaTime(), 0.001f, 0.1f);
        _clock += dt;
        float k = 1f - MathF.Exp(-dt * 14f);
        if (float.IsFinite(_winTarget))
        {
            _winShown += (_winTarget - _winShown) * k;
            if (MathF.Abs(_winShown - _winTarget) < 0.0004f)
            {
                _winShown = _winTarget;
            }
        }
        _deltaAlpha = MathF.Max(0f, _deltaAlpha - dt);
        ShowWin();
        foreach (Row r in _rows)
        {
            r.Tick(k);
        }
        if (_stale)
        {
            float a = Mathf.Lerp(_rowsBox.Modulate.A, 0.45f, k * 0.6f);
            _rowsBox.Modulate = new Color(1f, 1f, 1f, a);
            if (_clearAt > 0 && _clock >= _clearAt)
            {
                Empty(_statusAfterClear);
            }
        }

        object? held = _targets.Count > 0 ? SpireUiAnchors.HeldModel() : null;
        if (held != _held)
        {
            _held = held;
            RenderMarks();
        }
        else
        {
            PlaceMarks();
        }
        TickBarItem(dt);

        if (_dragging && !Input.IsMouseButtonPressed(MouseButton.Left))
        {
            _dragging = false;
            KeepPlace();
        }
        if (_panel.Visible)
        {
            Vector2 least = _panel.GetCombinedMinimumSize();
            if (_panel.Size.Y - least.Y > 0.5f || _panel.Size.X - least.X > 0.5f)
            {
                _panel.ResetSize();
            }
            if (!_dragging)
            {
                PlacePanel();
            }
        }
    }

    // ---------------------------------------------------------------- place and settings

    private Vector2 ScreenSize()
    {
        Vector2 s = _layer.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        return s.X > 0 && s.Y > 0 ? s : new Vector2(1920, 1080);
    }

    private void PlacePanel()
    {
        Vector2 screen = ScreenSize(), size = _panel.Size;
        float x = screen.X - (_set.Right ?? 8f) - size.X, y = _set.Top ?? 90f;
        _panel.Position = new Vector2(Math.Clamp(x, 0f, MathF.Max(0f, screen.X - size.X)), Math.Clamp(y, 0f, MathF.Max(0f, screen.Y - S(80))));
    }

    private void KeepPlace()
    {
        Vector2 screen = ScreenSize();
        _set.Right = screen.X - _panel.Position.X - _panel.Size.X;
        _set.Top = _panel.Position.Y;
        Save();
    }

    private void OnPanelInput(InputEvent e)
    {
        if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left } click)
        {
            if (click.Pressed && click.DoubleClick)
            {
                _dragging = false;
                _set.Right = _set.Top = null;
                PlacePanel();
                Save();
            }
            else if (click.Pressed)
            {
                _dragging = true;
                _dragOffset = _panel.GetGlobalMousePosition() - _panel.Position;
            }
            else if (_dragging)
            {
                _dragging = false;
                KeepPlace();
            }
            _panel.AcceptEvent();
        }
        else if (e is InputEventMouseMotion && _dragging)
        {
            Vector2 screen = ScreenSize(), p = _panel.GetGlobalMousePosition() - _dragOffset;
            _panel.Position = new Vector2(Math.Clamp(p.X, 0f, MathF.Max(0f, screen.X - _panel.Size.X)), Math.Clamp(p.Y, 0f, MathF.Max(0f, screen.Y - S(40))));
            _panel.AcceptEvent();
        }
    }

    private void Save()
    {
        try { _storage.WriteText(SettingsFile, JsonSerializer.Serialize(_set)); }
        catch { /* the overlay works without */ }
    }

    public void CycleMode() => ModeCycleRequested?.Invoke();
    public void StepOnce() => StepOnceRequested?.Invoke();
}

/// <summary>The game's own fonts for the overlay, and its few icons, drawn from short SVG strings.</summary>
internal static class HudFonts
{
    private static readonly Dictionary<string, (Font?, Font?)> Fonts = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Texture2D?> Icons = new(StringComparer.Ordinal);

    public static (Font? Body, Font? Bold) Get(string language)
    {
        if (Fonts.TryGetValue(language, out (Font?, Font?) known))
        {
            return known;
        }
        const string root = "res://themes/fonts/";
        (string body, string bold) = language switch
        {
            "zhs" => ("zhs/source_han_serif_sc_medium_shared.tres", "zhs/source_han_serif_sc_bold_shared.tres"),
            "zht" => ("zht/source_han_serif_tc_medium_shared.tres", "zht/source_han_serif_tc_bold_shared.tres"),
            "jpn" => ("jpn/noto_sans_cjkjp_medium_shared.tres", "jpn/noto_sans_cjkjp_bold_shared.tres"),
            "kor" => ("kor/gyeonggi_cheonnyeon_batang_bold_shared.tres", "kor/gyeonggi_cheonnyeon_batang_bold_shared.tres"),
            "rus" => ("rus/fira_sans_extra_condensed_regular_shared.tres", "rus/fira_sans_extra_condensed_bold_shared.tres"),
            _ => ("", ""),
        };
        Font? a = Load(body.Length > 0 ? root + body : "res://themes/kreon_regular_shared.tres"), b = Load(bold.Length > 0 ? root + bold : "res://themes/kreon_bold_shared.tres");
        return Fonts[language] = (a ?? b, b ?? a);
    }

    private static Font? Load(string path)
    {
        try
        {
            if (!ResourceLoader.Exists(path) || ResourceLoader.Load<Font>(path) is not { } font)
            {
                return null;
            }
            // A copy of its own with the engine's font behind it, so that signs the game's font lacks still show.
            FontVariation f = new() { BaseFont = font };
            if (ThemeDB.FallbackFont is { } fallback)
            {
                f.Fallbacks = new Godot.Collections.Array<Font> { fallback };
            }
            return f;
        }
        catch
        {
            return null;
        }
    }

    public static Texture2D? Icon(string shapes)
    {
        if (!Icons.TryGetValue(shapes, out Texture2D? icon))
        {
            try
            {
                Image image = new();
                string svg = "<svg xmlns='http://www.w3.org/2000/svg' width='24' height='24' viewBox='0 0 24 24' fill='none' stroke='#fff' stroke-width='1.9' stroke-linecap='round' stroke-linejoin='round'>" + shapes + "</svg>";
                if (image.LoadSvgFromString(svg, 4f) == Error.Ok)
                {
                    image.GenerateMipmaps();
                    icon = ImageTexture.CreateFromImage(image);
                }
            }
            catch { /* the button works without its picture */ }
            Icons[shapes] = icon;
        }
        return icon;
    }
}

using System.Linq;
using System.Numerics;
using Content.Shared._Colony.Mood;
using Content.Shared.Ghost.Components;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.Client._Colony.Mood;

/// <summary>
/// The overseer's bar at the top of the screen: a "Colonists" button that opens a scrollable menu of every
/// colonist's portrait grouped by department, and a button to drop into a body where the ghost is (or pop
/// back out as a ghost). In the menu, click a portrait to open that colonist's mood window; double-click
/// to jump to them and follow.
/// </summary>
public sealed class ColonistBar : BoxContainer
{
    private static readonly Color Good = Color.FromHex("#6fcf6f");
    private static readonly Color Okay = Color.FromHex("#d8d85a");
    private static readonly Color Warn = Color.FromHex("#e8a04a");
    private static readonly Color Bad = Color.FromHex("#e05555");
    private static readonly Color BarBackground = Color.FromHex("#1b1b22");
    private static readonly Color PanelColor = Color.FromHex("#16161ccc");
    private static readonly Color CardColor = Color.FromHex("#24242ccc");
    private static readonly Color HeaderColor = Color.FromHex("#a9b3c9");

    private const int Columns = 8;

    private readonly IEntityManager _entMan;
    private readonly IPlayerManager _player;
    private readonly Action<EntityUid> _onClick;
    private readonly Action<EntityUid> _onDoubleClick;

    private readonly Button _menuButton;
    private readonly Button _possessButton;
    private readonly PanelContainer _popup;
    private readonly BoxContainer _list;

    private EntityUid _lastClicked;
    private EntityUid _pendingClick;
    private float _clock;
    private float _lastClickTime;
    private bool _built;
    private readonly List<EntityUid> _shown = new();
    private readonly Dictionary<EntityUid, ProgressBar> _bars = new();
    private readonly Dictionary<EntityUid, Label> _moodLabels = new();
    private readonly Dictionary<EntityUid, Label> _statusLabels = new();

    public ColonistBar(IEntityManager entMan, IPlayerManager player, Action<EntityUid> onClick,
        Action<EntityUid> onDoubleClick, Action onDropIn, Action onPopOut)
    {
        _entMan = entMan;
        _player = player;
        _onClick = onClick;
        _onDoubleClick = onDoubleClick;
        Orientation = LayoutOrientation.Vertical;
        SeparationOverride = 4;
        HorizontalAlignment = HAlignment.Center;

        var row = new BoxContainer
        {
            Orientation = LayoutOrientation.Horizontal,
            SeparationOverride = 6,
            HorizontalAlignment = HAlignment.Center,
        };

        _menuButton = new Button { Text = "Colonists", ToggleMode = true, MinSize = new Vector2(140, 0) };
        _menuButton.OnToggled += args => _popup!.Visible = args.Pressed;
        row.AddChild(_menuButton);

        _possessButton = new Button { Text = "Drop in here", MinSize = new Vector2(120, 0) };
        _possessButton.OnPressed += _ =>
        {
            if (IsGhost())
                onDropIn();
            else
                onPopOut();
        };
        row.AddChild(_possessButton);
        AddChild(row);

        _list = new BoxContainer { Orientation = LayoutOrientation.Vertical, SeparationOverride = 6 };
        var scroll = new ScrollContainer
        {
            HScrollEnabled = false,
            SetSize = new Vector2(Columns * 84 + 24, 430),
        };
        scroll.AddChild(_list);

        _popup = new PanelContainer
        {
            Visible = false,
            PanelOverride = new StyleBoxFlat { BackgroundColor = PanelColor, ContentMarginLeftOverride = 8, ContentMarginRightOverride = 8, ContentMarginTopOverride = 6, ContentMarginBottomOverride = 6 },
            HorizontalAlignment = HAlignment.Center,
        };
        _popup.AddChild(scroll);
        AddChild(_popup);
    }

    private bool IsGhost()
    {
        return _player.LocalEntity is not { } me || _entMan.HasComponent<GhostComponent>(me);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        _clock += args.DeltaSeconds;

        // A single click that wasn't followed by a second one: open the mood window now.
        if (_pendingClick.IsValid() && _clock - _lastClickTime >= 0.35f)
        {
            var clicked = _pendingClick;
            _pendingClick = default;
            _onClick(clicked);
        }

        _possessButton.Text = IsGhost() ? "Drop in here" : "Pop out (ghost)";

        // Who should be in the menu right now.
        var current = new List<EntityUid>();
        var query = _entMan.AllEntityQueryEnumerator<ColonyMoodComponent>();
        while (query.MoveNext(out var uid, out _))
            current.Add(uid);

        current.Sort();
        _menuButton.Text = $"Colonists ({current.Count}) {(_popup.Visible ? "▴" : "▾")}";

        // Only rebuild while the menu is open; it's hidden otherwise.
        if (_popup.Visible && (!_built || !current.SequenceEqual(_shown)))
            Rebuild(current);

        if (!_popup.Visible)
            return;

        foreach (var (uid, bar) in _bars)
        {
            if (!_entMan.TryGetComponent(uid, out ColonyMoodComponent? mood))
                continue;

            bar.Value = mood.Mood;
            bar.ForegroundStyleBoxOverride = new StyleBoxFlat { BackgroundColor = MoodColor(mood.Mood) };
            if (_moodLabels.TryGetValue(uid, out var label))
                label.Text = $"Mood {mood.Mood:0}";

            // A short tag under the bar: BREAK in red, INSPIRED in green.
            if (_statusLabels.TryGetValue(uid, out var status) && _entMan.TryGetComponent(uid, out ColonistInfoComponent? info))
            {
                var inspired = info.Status.StartsWith("Inspired");
                status.Text = info.Status.Length == 0 ? " " : inspired ? "INSPIRED" :
                    info.Status.StartsWith("CATASTROPHIC") ? "!! CRISIS !!" : "BREAK";
                status.FontColorOverride = inspired ? Good : Bad;
            }
        }
    }

    private void Rebuild(List<EntityUid> colonists)
    {
        _built = true;
        _list.RemoveAllChildren();
        _bars.Clear();
        _moodLabels.Clear();
        _statusLabels.Clear();
        _shown.Clear();
        _shown.AddRange(colonists);

        if (colonists.Count == 0)
        {
            _list.AddChild(new Label { Text = "No colonists yet." });
            return;
        }

        // Group by department, Command first; within a department by job then name.
        var groups = colonists
            .Select(uid => (Uid: uid, Info: _entMan.GetComponentOrNull<ColonistInfoComponent>(uid)))
            .GroupBy(x => (Order: x.Info?.DepartmentOrder ?? 98, Name: x.Info?.Department is { Length: > 0 } d ? d : "Other"))
            .OrderBy(g => g.Key.Order)
            .ThenBy(g => g.Key.Name);

        foreach (var group in groups)
        {
            var members = group
                .OrderBy(x => x.Info?.Job ?? string.Empty)
                .ThenBy(x => _entMan.GetComponent<MetaDataComponent>(x.Uid).EntityName)
                .ToList();

            _list.AddChild(new Label
            {
                Text = $"{group.Key.Name} ({members.Count})",
                FontColorOverride = HeaderColor,
            });

            var grid = new GridContainer { Columns = Columns, HSeparationOverride = 4, VSeparationOverride = 4 };
            foreach (var (uid, info) in members)
                grid.AddChild(Card(uid, info));

            _list.AddChild(grid);
        }
    }

    private Control Card(EntityUid uid, ColonistInfoComponent? info)
    {
        var target = uid;
        var name = _entMan.GetComponent<MetaDataComponent>(uid).EntityName;
        var firstName = name.Split(' ')[0];

        var column = new BoxContainer { Orientation = LayoutOrientation.Vertical, MinSize = new Vector2(80, 0) };
        column.AddChild(new SpriteView(uid, _entMan) { Scale = new Vector2(2, 2), HorizontalAlignment = HAlignment.Center });
        column.AddChild(new Label { Text = firstName, HorizontalAlignment = HAlignment.Center, ClipText = true });
        column.AddChild(new Label
        {
            Text = info?.Job ?? string.Empty,
            HorizontalAlignment = HAlignment.Center,
            ClipText = true,
            FontColorOverride = HeaderColor,
        });

        var bar = new ProgressBar
        {
            MinValue = 0,
            MaxValue = 100,
            MinSize = new Vector2(64, 8),
            HorizontalAlignment = HAlignment.Center,
            BackgroundStyleBoxOverride = new StyleBoxFlat { BackgroundColor = BarBackground },
            ForegroundStyleBoxOverride = new StyleBoxFlat { BackgroundColor = Good },
        };
        column.AddChild(bar);
        _bars[uid] = bar;

        var statusLabel = new Label { Text = " ", HorizontalAlignment = HAlignment.Center };
        column.AddChild(statusLabel);
        _statusLabels[uid] = statusLabel;

        var panel = new PanelContainer { PanelOverride = new StyleBoxFlat { BackgroundColor = CardColor } };
        panel.AddChild(column);

        var button = new ContainerButton { ToolTip = $"{name}\n{info?.Job}\nClick: mood and thoughts\nDouble-click: jump to and follow" };
        button.AddChild(panel);
        button.OnPressed += _ =>
        {
            // Two clicks on the same portrait within 0.35 s = double click: jump to them and follow.
            // A single click only opens their mood window once that time has passed, so the window doesn't pop up
            // over the menu and swallow the second click.
            var now = _clock;
            if (_lastClicked == target && now - _lastClickTime < 0.35f)
            {
                _lastClicked = default;
                _pendingClick = default;
                _onDoubleClick(target);
                return;
            }

            _lastClicked = target;
            _lastClickTime = now;
            _pendingClick = target;
        };

        return button;
    }

    private static Color MoodColor(float mood)
    {
        if (mood >= 55)
            return Good;
        if (mood >= 40)
            return Okay;
        if (mood >= 25)
            return Warn;
        return Bad;
    }
}

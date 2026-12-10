using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace MissionGunner
{
    internal static partial class LoadoutKit
    {
        /// <summary>
        /// The pre-spawn bag editor.
        ///
        /// This is a screen of its own rather than a panel over the loadout. Opening it puts the
        /// native loadout panel away and closing it brings the panel back, which is what the game
        /// does for its own weapon picker. The left side is the same six by six grid the in-match
        /// backpack draws, so what is packed here is what the bag looks like once the boots are on
        /// the ground. The right side lists what can be packed, one row per supply, with a plus on
        /// the row and a minus beside the count.
        ///
        /// Every redraw builds the tiles from scratch. The bag holds at most a few dozen things, so
        /// the cost is nothing, and no tile can show a stale item or a stale place in the grid.
        /// </summary>
        private sealed class KitView
        {
            private const float HeaderHeight = 62f;
            private const float FooterHeight = 36f;
            private const float PanelHead = 44f;
            private const float Padding = 14f;
            private const float Gap = 18f;
            private const float RowHeight = 68f;
            private const float MagazineLine = 30f;
            private const float MinusWidth = 30f;
            private const float CountWidth = 54f;
            private const float CostWidth = 118f;

            private static readonly Color Dimmed = new Color(0.09f, 0.11f, 0.12f, 0.62f);
            // The loadout screen's own panel tint, so the bag reads like a page of the same menu.
            private static readonly Color32 Backdrop = new Color32(31, 40, 45, 255);
            private static readonly Color32 Sheen = new Color32(104, 124, 132, 96);
            private static readonly Color32 PanelFill = new Color32(15, 21, 25, 208);

            private readonly TacticalOverlay Overlay =
                new TacticalOverlay("MissionGunner.Kit", HudLayers.InventoryOrder + 10, true);
            private readonly Image _screen;
            private readonly RawImage _sheen;
            private readonly Text _heading;
            private readonly Text _points;
            private readonly Image _closeHit;
            private readonly Text _close;
            private readonly Panel _bag;
            private readonly Panel _catalog;
            private readonly RectTransform _grid;
            private readonly Image[] _cells = new Image[InventoryGrid.Columns * InventoryGrid.Rows];
            private readonly Text _magazines;
            private readonly Text _status;
            private readonly List<KitTile> _tiles = new List<KitTile>();
            private readonly List<Row> _rows = new List<Row>();
            private float _cell = 64f;
            private int _built = -1;
            private bool _geometry = true;
            private bool _shown;
            private float _noticeUntil;
            private string _notice;

            internal bool Alive { get { return Overlay.Root != null; } }

            /// <summary>Whether the screen is actually up, as opposed to built and put away.</summary>
            internal bool Shown { get { return _shown && Overlay.Root != null; } }

            internal KitView()
            {
                var root = Overlay.Root;
                _screen = TacticalOverlay.Block(root, "Screen", Backdrop, true);
                TacticalOverlay.Stretch(_screen.rectTransform);
                _sheen = TacticalOverlay.Gradient(root, "Sheen", Sheen);
                TacticalOverlay.Stretch(_sheen.rectTransform);

                _heading = TacticalOverlay.SingleLine(root, "Title", 34, TacticalOverlay.Paper,
                    TextAnchor.MiddleLeft, true);
                _heading.text = "Loadout bag";

                _points = TacticalOverlay.SingleLine(root, "Points", 21, TacticalOverlay.Accent,
                    TextAnchor.MiddleRight, true);

                _closeHit = TacticalOverlay.Block(root, "Close", TacticalOverlay.Well, true);
                var closeButton = _closeHit.gameObject.AddComponent<Button>();
                closeButton.targetGraphic = _closeHit;
                var colors = closeButton.colors;
                colors.highlightedColor = new Color(1.5f, 1.4f, 1.2f, 1f);
                colors.colorMultiplier = 1f;
                closeButton.colors = colors;
                closeButton.onClick.AddListener(CloseEditor);
                _close = TacticalOverlay.SingleLine(_closeHit.rectTransform, "Hint", 15, TacticalOverlay.Paper,
                    TextAnchor.MiddleCenter);
                TacticalOverlay.Stretch(_close.rectTransform);

                _bag = new Panel(root, "Bag", PanelFill);
                _catalog = new Panel(root, "Supplies", PanelFill);
                _grid = TacticalOverlay.Node(_bag.Root, "Bag grid");
                for (int i = 0; i < _cells.Length; i++)
                {
                    _cells[i] = TacticalOverlay.Block(_grid, "Cell", TacticalOverlay.Well);
                }
                _magazines = TacticalOverlay.SingleLine(_bag.Root, "Magazines", 14, TacticalOverlay.Accent,
                    TextAnchor.MiddleLeft);

                _status = TacticalOverlay.SingleLine(root, "Status", 15, TacticalOverlay.Muted, TextAnchor.MiddleLeft);
            }

            internal void Show()
            {
                var localEvents = Overlay.Root.GetComponent<EventSystem>();
                if (EventSystem.current == null && localEvents == null)
                {
                    localEvents = Overlay.Root.gameObject.AddComponent<EventSystem>();
                    localEvents.sendNavigationEvents = false;
                    Overlay.Root.gameObject.AddComponent<StandaloneInputModule>();
                }
                if (localEvents != null)
                {
                    localEvents.enabled = EventSystem.current == null || EventSystem.current == localEvents;
                }
                Overlay.Open();
                _shown = true;
                _geometry = true;
                _close.text = AheadsInput.Label(AheadsInput.Action.Dismiss) + "   Back";
                _notice = null;
                _noticeUntil = 0f;
            }

            internal void Hide()
            {
                _shown = false;
                Overlay.Hide();
            }

            internal void Destroy()
            {
                _shown = false;
                Overlay.Destroy();
            }

            internal void Tick()
            {
                if (!_shown) { return; }
                if (Overlay.Update(760f, 980f)) { _geometry = true; }
                if (_geometry)
                {
                    _geometry = false;
                    Layout();
                    Rebuild();
                    Refresh();
                    return;
                }
                if (_built != Version) { Rebuild(); }
                Refresh();
            }

            // ------------------------------------------------------------------ layout

            private void Layout()
            {
                Rect safe = Overlay.Safe;
                float width = Mathf.Min(1240f, Mathf.Max(560f, safe.width - 48f));
                float height = Mathf.Min(Mathf.Max(420f, safe.height - 48f), 900f);
                float left = safe.center.x - width * 0.5f;
                float top = safe.center.y - height * 0.5f;
                float bodyTop = top + HeaderHeight;
                float bodyHeight = height - HeaderHeight - FooterHeight;

                float bagWidth = Mathf.Min(width * 0.55f, InventoryGrid.Columns * 96f + 2f * Padding + 6f);
                _cell = Mathf.Max(1f, Mathf.Floor(Mathf.Min(
                    (bodyHeight - PanelHead - Padding - MagazineLine) / InventoryGrid.Rows,
                    (bagWidth - 2f * Padding) / InventoryGrid.Columns)));
                bagWidth = InventoryGrid.Columns * _cell + 2f * Padding + 6f;
                float catalogWidth = Mathf.Max(220f, width - bagWidth - Gap);

                TacticalOverlay.Place(_heading.rectTransform, new Rect(left, top + 6f, width * 0.40f,
                    HeaderHeight - 14f));
                TacticalOverlay.Place(_points.rectTransform, new Rect(left + width * 0.40f, top + 8f,
                    width * 0.42f, HeaderHeight - 18f));
                TacticalOverlay.Place(_closeHit.rectTransform, new Rect(left + width - 176f, top + 11f, 176f, 38f));

                _bag.Place(new Rect(left, bodyTop, bagWidth, bodyHeight));
                _catalog.Place(new Rect(left + bagWidth + Gap, bodyTop, catalogWidth, bodyHeight));

                TacticalOverlay.Place(_grid, new Rect(Padding, PanelHead,
                    InventoryGrid.Columns * _cell, InventoryGrid.Rows * _cell));
                TacticalOverlay.Place(_magazines.rectTransform, new Rect(Padding,
                    PanelHead + InventoryGrid.Rows * _cell + 6f, bagWidth - 2f * Padding, MagazineLine - 6f));
                for (int i = 0; i < _cells.Length; i++)
                {
                    TacticalOverlay.Place(_cells[i].rectTransform, CellRect(i % InventoryGrid.Columns,
                        i / InventoryGrid.Columns, 1, 1));
                }

                TacticalOverlay.Place(_status.rectTransform,
                    new Rect(left, top + height - FooterHeight + 4f, width, FooterHeight - 8f));
            }

            private Rect CellRect(int x, int y, int width, int height)
            {
                return new Rect(x * _cell, y * _cell, width * _cell - 3f, height * _cell - 3f);
            }

            /// <summary>
            /// Puts a sprite in the middle of a box at its own proportions, the way the in-match
            /// backpack draws one. The rect is the whole box, and <c>preserveAspect</c> keeps the
            /// sprite from being pulled to the box. The pivot is the sprite's middle, so the
            /// position is the middle of the box and nothing drifts to a corner.
            /// </summary>
            private static void FitIcon(Image icon, Rect area)
            {
                var rect = icon.rectTransform;
                rect.anchorMin = rect.anchorMax = Vector2.up;
                rect.pivot = Vector2.one * 0.5f;
                rect.sizeDelta = new Vector2(Mathf.Max(1f, area.width), Mathf.Max(1f, area.height));
                rect.anchoredPosition = new Vector2(area.x + area.width * 0.5f,
                    -(area.y + area.height * 0.5f));
            }

            // ------------------------------------------------------------------ content

            private void Rebuild()
            {
                RebuildTiles();
                RebuildRows();
                _magazines.text = MagazineSummary();
                _magazines.color = MagazineCopies > 0 ? TacticalOverlay.Accent : TacticalOverlay.Muted;
                _built = Version;
            }

            private void RebuildTiles()
            {
                foreach (var tile in _tiles) { tile.Destroy(); }
                _tiles.Clear();

                var items = Items;
                for (int i = 0; i < items.Count; i++)
                {
                    var entry = items[i];
                    var tile = new KitTile(_grid, Remove);
                    tile.SetEntry(entry);
                    tile.Place(CellRect(entry.X, entry.Y, entry.Columns, entry.Rows), _cell);
                    _tiles.Add(tile);
                }
                _bag.Detail.text = items.Count + " / " + _cells.Length;
            }

            private void RebuildRows()
            {
                foreach (var row in _rows) { row.Destroy(); }
                _rows.Clear();

                var catalog = Catalog();
                float width = Mathf.Max(1f, _catalog.Root.rect.width - 2f * Padding);
                float available = Mathf.Max(1f, _catalog.Root.rect.height - PanelHead - Padding);
                float height = Mathf.Min(RowHeight, available / Mathf.Max(1, catalog.Count));
                for (int i = 0; i < catalog.Count; i++)
                {
                    var row = new Row(_catalog.Root, catalog[i], Add, Remove);
                    row.Place(new Rect(Padding, PanelHead + i * height, width, height - 6f));
                    _rows.Add(row);
                }
                _catalog.Detail.text = catalog.Count.ToString();
            }

            private void Add(CatalogItem item)
            {
                if (Remaining < item.Cost)
                {
                    Notice(item.Weapon != null ? "Not enough points for a magazine" : "Not enough points for a dressing");
                    return;
                }
                bool added = item.Weapon != null ? AddMagazine(item.Weapon) : AddItem(item.Item);
                if (added) { return; }
                Notice("The bag has no room for another item");
            }

            private void Remove(CatalogItem item)
            {
                if (item.Weapon != null) { RemoveMagazine(item.Weapon); }
                else { RemoveItem(FindItem(item.Item)); }
            }

            private void Remove(InventoryEntry entry)
            {
                if (entry != null) { RemoveItem(entry); }
            }

            private void Notice(string text)
            {
                _notice = text;
                _noticeUntil = Time.unscaledTime + 2.5f;
            }

            private void Refresh()
            {
                _points.text = "Points " + Remaining + " of " + Budget;
                _points.color = Remaining > 0 ? TacticalOverlay.Accent : TacticalOverlay.Muted;

                bool notice = _notice != null && Time.unscaledTime < _noticeUntil;
                if (!notice) { _notice = null; }
                _status.text = notice ? _notice : "Click a supply to pack it     /     Click a bag item or a minus to take one back";
                _status.color = notice ? TacticalOverlay.Accent : TacticalOverlay.Muted;

                foreach (var row in _rows) { row.Refresh(); }
            }

            // ------------------------------------------------------------------ pieces

            private sealed class Panel
            {
                internal readonly RectTransform Root;
                internal readonly Text Detail;
                private readonly Text _title;
                private readonly Image _rule;

                internal Panel(RectTransform parent, string title, Color32 fill)
                {
                    Root = TacticalOverlay.Node(parent, title);
                    var surface = TacticalOverlay.Gradient(Root, "Glass", fill);
                    TacticalOverlay.Stretch(surface.rectTransform);
                    _title = TacticalOverlay.SingleLine(Root, "Heading", 19, TacticalOverlay.Paper,
                        TextAnchor.MiddleLeft, true);
                    _title.text = title;
                    Detail = TacticalOverlay.SingleLine(Root, "Count", 14, TacticalOverlay.Muted, TextAnchor.MiddleRight);
                    _rule = TacticalOverlay.Block(Root, "Header divider", TacticalOverlay.Hairline);
                }

                internal void Place(Rect rect)
                {
                    TacticalOverlay.Place(Root, rect);
                    TacticalOverlay.Place(_title.rectTransform, new Rect(14f, 2f, rect.width - 110f, 34f));
                    TacticalOverlay.Place(Detail.rectTransform, new Rect(rect.width - 96f, 2f, 82f, 34f));
                    TacticalOverlay.Place(_rule.rectTransform, new Rect(13f, 38f, rect.width - 26f, 1f));
                }
            }

            private sealed class KitTile
            {
                internal readonly RectTransform Root;
                private readonly Image _surface;
                private readonly Image _icon;
                private readonly System.Action<InventoryEntry> _remove;
                private InventoryEntry _entry;

                internal KitTile(RectTransform parent, System.Action<InventoryEntry> remove)
                {
                    _remove = remove;
                    _surface = TacticalOverlay.Block(parent, "Bag item", TacticalOverlay.Tile, true);
                    Root = _surface.rectTransform;
                    var button = _surface.gameObject.AddComponent<Button>();
                    button.targetGraphic = _surface;
                    var colors = button.colors;
                    colors.highlightedColor = new Color(1.55f, 1.45f, 1.25f, 1f);
                    colors.pressedColor = new Color(1.85f, 1.65f, 1.35f, 1f);
                    colors.colorMultiplier = 1f;
                    button.colors = colors;
                    button.onClick.AddListener(Click);

                    _icon = TacticalOverlay.Block(Root, "Item icon", Color.white);
                    _icon.raycastTarget = false;
                    _icon.preserveAspect = true;
                    _icon.useSpriteMesh = true;
                }

                internal void SetEntry(InventoryEntry entry)
                {
                    _entry = entry;
                    var sprite = entry != null ? Inventory.IconFor(entry.Item, entry.Weapon) : null;
                    _icon.sprite = sprite;
                    _icon.enabled = sprite != null;
                }

                internal void Place(Rect bounds, float cell)
                {
                    TacticalOverlay.Place(Root, bounds);
                    float inset = Mathf.Clamp(cell * 0.12f, 3f, 10f);
                    FitIcon(_icon, new Rect(inset, inset, Mathf.Max(1f, bounds.width - 2f * inset),
                        Mathf.Max(1f, bounds.height - 2f * inset)));
                }

                internal void Destroy()
                {
                    if (Root == null) { return; }
                    Root.gameObject.SetActive(false);
                    Object.Destroy(Root.gameObject);
                }

                private void Click()
                {
                    if (_entry != null) { _remove(_entry); }
                }
            }

            private sealed class Row
            {
                private readonly Image _surface;
                private readonly Image _icon;
                private readonly Text _name;
                private readonly Text _detail;
                private readonly Text _cost;
                private readonly Text _count;
                private readonly Image _minusHit;
                private readonly Text _minus;
                private readonly CatalogItem _item;

                internal Row(RectTransform parent, CatalogItem item, System.Action<CatalogItem> add,
                    System.Action<CatalogItem> remove)
                {
                    _item = item;
                    _surface = TacticalOverlay.Block(parent, "Supply", TacticalOverlay.Well, true);
                    var button = _surface.gameObject.AddComponent<Button>();
                    button.targetGraphic = _surface;
                    var colors = button.colors;
                    colors.highlightedColor = new Color(1.5f, 1.4f, 1.2f, 1f);
                    colors.colorMultiplier = 1f;
                    button.colors = colors;
                    button.onClick.AddListener(delegate { add(_item); });

                    _icon = TacticalOverlay.Block(_surface.rectTransform, "Icon", Color.white);
                    _icon.raycastTarget = false;
                    _icon.preserveAspect = true;
                    _icon.useSpriteMesh = true;
                    _icon.sprite = item.Icon;
                    _icon.enabled = item.Icon != null;

                    _name = TacticalOverlay.SingleLine(_surface.rectTransform, "Name", 17, TacticalOverlay.Paper,
                        TextAnchor.MiddleLeft, true);
                    _name.text = item.Name;
                    _detail = TacticalOverlay.SingleLine(_surface.rectTransform, "Detail", 13,
                        TacticalOverlay.Muted, TextAnchor.MiddleLeft);
                    _detail.text = item.Detail;
                    _cost = TacticalOverlay.SingleLine(_surface.rectTransform, "Cost", 15,
                        TacticalOverlay.Accent, TextAnchor.MiddleRight, true);
                    _count = TacticalOverlay.SingleLine(_surface.rectTransform, "Count", 15,
                        TacticalOverlay.Paper, TextAnchor.MiddleRight, true);

                    _minusHit = TacticalOverlay.Block(_surface.rectTransform, "Take back", TacticalOverlay.Hover, true);
                    var minusButton = _minusHit.gameObject.AddComponent<Button>();
                    minusButton.targetGraphic = _minusHit;
                    var minusColors = minusButton.colors;
                    minusColors.highlightedColor = new Color(1.35f, 1.2f, 1f, 1f);
                    minusColors.colorMultiplier = 1f;
                    minusButton.colors = minusColors;
                    minusButton.onClick.AddListener(delegate { remove(_item); });
                    _minus = TacticalOverlay.SingleLine(_minusHit.rectTransform, "Sign", 20, TacticalOverlay.Paper,
                        TextAnchor.MiddleCenter, true);
                    _minus.text = "-";
                    TacticalOverlay.Stretch(_minus.rectTransform);
                }

                internal void Place(Rect bounds)
                {
                    TacticalOverlay.Place(_surface.rectTransform, bounds);

                    float width = bounds.width;
                    float height = bounds.height;
                    FitIcon(_icon, new Rect(12f, (height - 46f) * 0.5f, 46f, 46f));

                    float right = width - 12f;
                    TacticalOverlay.Place(_minusHit.rectTransform, new Rect(right - MinusWidth,
                        (height - 30f) * 0.5f, MinusWidth, 30f));
                    right -= MinusWidth + 8f;
                    TacticalOverlay.Place(_count.rectTransform, new Rect(right - CountWidth, (height - 24f) * 0.5f,
                        CountWidth, 24f));
                    right -= CountWidth + 6f;
                    TacticalOverlay.Place(_cost.rectTransform, new Rect(right - CostWidth, (height - 24f) * 0.5f,
                        CostWidth, 24f));
                    right -= CostWidth + 10f;

                    float textWidth = Mathf.Max(40f, right - 70f);
                    TacticalOverlay.Place(_name.rectTransform, new Rect(70f, 6f, textWidth, height * 0.5f - 4f));
                    TacticalOverlay.Place(_detail.rectTransform, new Rect(70f, height * 0.5f + 1f, textWidth,
                        height * 0.5f - 7f));
                }

                internal void Refresh()
                {
                    int count = _item.Weapon != null ? CountMagazines(_item.Weapon) : CountItem(_item.Item);
                    _count.text = count > 0 ? "x" + count : "";
                    _cost.text = _item.Cost + (_item.Cost == 1 ? " point" : " points");
                    bool afford = Remaining >= _item.Cost;
                    _surface.color = afford ? (Color)TacticalOverlay.Well : Dimmed;
                    _name.color = afford ? TacticalOverlay.Paper : TacticalOverlay.Muted;
                    bool show = count > 0;
                    if (_minusHit.gameObject.activeSelf != show) { _minusHit.gameObject.SetActive(show); }
                }

                internal void Destroy()
                {
                    if (_surface == null) { return; }
                    _surface.gameObject.SetActive(false);
                    Object.Destroy(_surface.gameObject);
                }
            }
        }
    }
}

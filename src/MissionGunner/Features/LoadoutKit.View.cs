using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace MissionGunner
{
    internal static partial class LoadoutKit
    {
        /// <summary>
        /// The pre-spawn bag editor. One screen, two columns and a budget line.
        ///
        /// The left column is the same 6x6 grid the in-match backpack draws, which means what the
        /// player packs is what the bag looks like when the boots hit the ground. The right column
        /// lists what can be packed, one row per supply, with its cost. A click on a row adds one, a
        /// click on a bag item takes it back. Nothing drags here on purpose. This is a menu the
        /// player reads and clicks while waiting to deploy, not a place to manage loot.
        /// </summary>
        private sealed class KitView
        {
            private const float HeaderHeight = 54f;
            private const float RowHeight = 64f;
            private const float PanelHead = 44f;
            private const float Padding = 12f;

            private readonly TacticalOverlay Overlay =
                new TacticalOverlay("MissionGunner.Kit", HudLayers.InventoryOrder + 10, true);
            private readonly RawImage _scrim;
            private readonly Text _heading;
            private readonly Image _closeHit;
            private readonly Text _close;
            private readonly Panel _bag;
            private readonly Panel _catalog;
            private readonly RectTransform _grid;
            private readonly Image[] _cells = new Image[InventoryGrid.Columns * InventoryGrid.Rows];
            private readonly Text _points;
            private readonly Text _status;
            private readonly List<KitTile> _tiles = new List<KitTile>();
            private readonly List<Row> _rows = new List<Row>();
            private float _cell = 64f;
            private bool _dirty = true;
            private bool _shown;
            private float _noticeUntil;
            private string _notice;

            internal bool Alive { get { return Overlay.Root != null; } }

            internal KitView()
            {
                var root = Overlay.Root;
                _scrim = TacticalOverlay.Gradient(root, "Scene tint", new Color32(9, 15, 18, 216));
                TacticalOverlay.Stretch(_scrim.rectTransform);
                _scrim.raycastTarget = true;

                _heading = TacticalOverlay.SingleLine(root, "Title", 32, TacticalOverlay.Paper,
                    TextAnchor.MiddleLeft, true);
                _heading.text = "Loadout bag";

                _closeHit = TacticalOverlay.Block(root, "Close", TacticalOverlay.Well, true);
                var closeButton = _closeHit.gameObject.AddComponent<Button>();
                closeButton.targetGraphic = _closeHit;
                closeButton.onClick.AddListener(CloseEditor);
                _close = TacticalOverlay.SingleLine(_closeHit.rectTransform, "Hint", 15, TacticalOverlay.Paper,
                    TextAnchor.MiddleCenter);
                TacticalOverlay.Stretch(_close.rectTransform);

                _bag = new Panel(root, "Bag");
                _catalog = new Panel(root, "Supplies");
                _grid = TacticalOverlay.Node(_bag.Root, "Bag grid");
                for (int i = 0; i < _cells.Length; i++)
                {
                    _cells[i] = TacticalOverlay.Block(_grid, "Cell", TacticalOverlay.Well);
                }

                _points = TacticalOverlay.SingleLine(root, "Points", 19, TacticalOverlay.Accent,
                    TextAnchor.MiddleLeft, true);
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
                _close.text = AheadsInput.Label(AheadsInput.Action.Dismiss) + "   Close";
                _notice = null;
                _noticeUntil = 0f;
                _dirty = true;
            }

            internal void Hide()
            {
                _shown = false;
                Overlay.Hide();
            }

            internal void Destroy()
            {
                Overlay.Destroy();
            }

            internal void Tick()
            {
                if (!_shown) { return; }
                if (Overlay.Update(760f, 980f)) { _dirty = true; }
                if (_dirty)
                {
                    _dirty = false;
                    Layout();
                    Rebuild();
                }
                Refresh();
            }

            // ------------------------------------------------------------------ layout

            private void Layout()
            {
                Rect safe = Overlay.Safe;
                float width = Mathf.Min(1180f, safe.width - 40f);
                float height = Mathf.Min(safe.height - 80f, 800f);
                float x = safe.center.x - width * 0.5f;
                float y = safe.center.y - height * 0.5f;

                _cell = Mathf.Max(1f, Mathf.Floor(Mathf.Min(72f, (height - 210f) / InventoryGrid.Rows)));
                float gridWidth = InventoryGrid.Columns * _cell + 2f * Padding + 12f;
                float bodyHeight = InventoryGrid.Rows * _cell + PanelHead + Padding;
                float bodyTop = y + HeaderHeight + 6f;

                TacticalOverlay.Place(_heading.rectTransform, new Rect(x, y, width - 190f, HeaderHeight));
                TacticalOverlay.Place(_closeHit.rectTransform, new Rect(x + width - 160f, y + 8f, 160f, 40f));
                _bag.Place(new Rect(x, bodyTop, gridWidth, bodyHeight));
                _catalog.Place(new Rect(x + gridWidth + 16f, bodyTop, width - gridWidth - 16f, bodyHeight));

                TacticalOverlay.Place(_grid, new Rect(Padding, PanelHead,
                    InventoryGrid.Columns * _cell, InventoryGrid.Rows * _cell));
                for (int i = 0; i < _cells.Length; i++)
                {
                    TacticalOverlay.Place(_cells[i].rectTransform, CellRect(i % InventoryGrid.Columns,
                        i / InventoryGrid.Columns, 1, 1));
                }

                float footerTop = bodyTop + bodyHeight + 12f;
                TacticalOverlay.Place(_points.rectTransform, new Rect(x, footerTop, width * 0.5f, 34f));
                TacticalOverlay.Place(_status.rectTransform, new Rect(x + width * 0.5f, footerTop + 2f,
                    width * 0.5f, 30f));
            }

            private Rect CellRect(int x, int y, int width, int height)
            {
                return new Rect(x * _cell, y * _cell, width * _cell - 2f, height * _cell - 2f);
            }

            // ------------------------------------------------------------------ content

            private void Rebuild()
            {
                RebuildTiles();
                RebuildRows();
            }

            private void RebuildTiles()
            {
                var items = Items;
                while (_tiles.Count < items.Count) { _tiles.Add(new KitTile(_grid, Remove)); }
                for (int i = 0; i < items.Count; i++)
                {
                    var entry = items[i];
                    var tile = _tiles[i];
                    tile.SetEntry(entry);
                    tile.Place(CellRect(entry.X, entry.Y, entry.Columns, entry.Rows), _cell);
                }
                for (int i = items.Count; i < _tiles.Count; i++)
                {
                    _tiles[i].Root.gameObject.SetActive(false);
                }
            }

            private void RebuildRows()
            {
                foreach (var row in _rows) { row.Destroy(); }
                _rows.Clear();

                var catalog = Catalog();
                float width = _catalog.Root.rect.width - 2f * Padding;
                for (int i = 0; i < catalog.Count; i++)
                {
                    var item = catalog[i];
                    var row = new Row(_catalog.Root, item, Add);
                    row.Place(new Rect(Padding, PanelHead + i * RowHeight, width, RowHeight - 8f));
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
                if (added) { _dirty = true; return; }
                Notice("The bag has no room for another item");
            }

            private void Remove(InventoryEntry entry)
            {
                if (entry != null && RemoveItem(entry)) { _dirty = true; }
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
                _bag.Detail.text = Items.Count + " / " + _cells.Length;

                bool notice = _notice != null && Time.unscaledTime < _noticeUntil;
                if (!notice) { _notice = null; }
                _status.text = notice ? _notice : "Click a supply to pack it     /     Click a bag item to take it back";
                _status.color = notice ? TacticalOverlay.Accent : TacticalOverlay.Muted;

                foreach (var row in _rows)
                {
                    row.Refresh();
                }
            }

            // ------------------------------------------------------------------ pieces

            private sealed class Panel
            {
                internal readonly RectTransform Root;
                internal readonly Text Detail;
                private readonly Text _title;
                private readonly Image _rule;

                internal Panel(RectTransform parent, string title)
                {
                    Root = TacticalOverlay.Node(parent, title);
                    var surface = TacticalOverlay.Gradient(Root, "Glass", TacticalOverlay.Glass);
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
                    TacticalOverlay.Place(_title.rectTransform, new Rect(13f, 2f, rect.width - 105f, 34f));
                    TacticalOverlay.Place(Detail.rectTransform, new Rect(rect.width - 90f, 2f, 76f, 34f));
                    TacticalOverlay.Place(_rule.rectTransform, new Rect(12f, 36f, rect.width - 24f, 1f));
                }
            }

            private sealed class KitTile
            {
                internal readonly RectTransform Root;
                private readonly Image _surface;
                private readonly Image _icon;
                private InventoryEntry _entry;
                private readonly System.Action<InventoryEntry> _remove;

                internal KitTile(RectTransform parent, System.Action<InventoryEntry> remove)
                {
                    _remove = remove;
                    _surface = TacticalOverlay.Block(parent, "Bag item", TacticalOverlay.Tile, true);
                    Root = _surface.rectTransform;
                    var button = _surface.gameObject.AddComponent<Button>();
                    button.targetGraphic = _surface;
                    button.onClick.AddListener(Click);
                    _icon = TacticalOverlay.Block(Root, "Item icon", Color.white);
                    _icon.raycastTarget = false;
                    _icon.preserveAspect = true;
                }

                internal void SetEntry(InventoryEntry entry)
                {
                    if (_entry == entry) { return; }
                    _entry = entry;
                    var sprite = entry != null ? Inventory.IconFor(entry.Item, entry.Weapon) : null;
                    _icon.sprite = sprite;
                    _icon.enabled = sprite != null;
                }

                internal void Place(Rect bounds, float cell)
                {
                    Root.gameObject.SetActive(true);
                    TacticalOverlay.Place(Root, bounds);
                    float inset = Mathf.Clamp(cell * 0.11f, 3f, 9f);
                    var icon = _icon.rectTransform;
                    icon.anchoredPosition = new Vector2(bounds.width * 0.5f, -bounds.height * 0.5f);
                    icon.sizeDelta = new Vector2(Mathf.Max(1f, bounds.width - 2f * inset),
                        Mathf.Max(1f, bounds.height - 2f * inset));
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
                private readonly CatalogItem _item;

                internal Row(RectTransform parent, CatalogItem item, System.Action<CatalogItem> add)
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
                    _count = TacticalOverlay.SingleLine(_surface.rectTransform, "Count", 13,
                        TacticalOverlay.Muted, TextAnchor.MiddleRight);
                }

                internal void Place(Rect bounds)
                {
                    TacticalOverlay.Place(_surface.rectTransform, bounds);
                    TacticalOverlay.Place(_icon.rectTransform, new Rect(10f, (bounds.height - 44f) * 0.5f, 44f, 44f));
                    float textWidth = Mathf.Max(40f, bounds.width - 64f - 96f);
                    TacticalOverlay.Place(_name.rectTransform, new Rect(64f, 6f, textWidth, 24f));
                    TacticalOverlay.Place(_detail.rectTransform, new Rect(64f, 30f, textWidth, 22f));
                    TacticalOverlay.Place(_cost.rectTransform, new Rect(bounds.width - 92f, 6f, 82f, 24f));
                    TacticalOverlay.Place(_count.rectTransform, new Rect(bounds.width - 92f, 30f, 82f, 22f));
                }

                internal void Refresh()
                {
                    int count = _item.Weapon != null ? CountMagazines(_item.Weapon) : CountItem(_item.Item);
                    _count.text = count > 0 ? "x" + count : "";
                    _cost.text = _item.Cost + (_item.Cost == 1 ? " point" : " points");
                    bool afford = Remaining >= _item.Cost;
                    _surface.color = afford ? (Color)TacticalOverlay.Well : new Color(0.1f, 0.12f, 0.13f, 0.5f);
                    _name.color = afford ? TacticalOverlay.Paper : TacticalOverlay.Muted;
                }

                internal void Destroy()
                {
                    if (_surface != null)
                    {
                        _surface.gameObject.SetActive(false);
                        Object.Destroy(_surface.gameObject);
                    }
                }
            }
        }
    }
}

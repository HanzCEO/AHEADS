using UnityEngine;

namespace MissionGunner
{
    internal struct InventoryLayout
    {
        private const float Padding = 12f;
        private const float Gap = 16f;
        private const float PanelHead = 49f;
        private readonly bool _wide;
        internal readonly float Cell;
        internal readonly Rect Title;
        internal readonly Rect Close;
        internal readonly Rect Vicinity;
        internal readonly Rect Backpack;
        internal readonly Rect Equipped;
        internal readonly Rect Footer;
        internal readonly Rect FooterRule;

        internal InventoryLayout(Rect safe)
        {
            _wide = safe.width >= 1040f;
            float width = Mathf.Min(1370f, safe.width - 40f);
            float height = safe.height - 132f;
            float cellWidth = _wide ? (width - 2f * Gap - 100f) / 16f : (width - Gap - 72f) / 12f;
            Cell = Mathf.Max(1f, Mathf.Floor(Mathf.Min(76f, cellWidth, (height - PanelHead - Padding) / 6f)));
            float gridWidth = 6f * Cell + 36f;
            float bodyHeight = PanelHead + 6f * Cell + Padding;
            float gearWidth = _wide ? 4f * Cell + 28f : gridWidth;
            float gearHeight = _wide ? bodyHeight : PanelHead + 2.18f * Cell + Padding;
            float groupWidth = 2f * gridWidth + Gap + (_wide ? gearWidth + Gap : 0f);
            float x = safe.center.x - groupWidth * 0.5f;
            float y = safe.center.y - (bodyHeight + 95f) * 0.5f;
            float top = y + 62f;

            Title = new Rect(x, y, groupWidth - 144f, 50f);
            Close = new Rect(x + groupWidth - 118f, y + 9f, 118f, 32f);
            Vicinity = new Rect(x, top, gridWidth, _wide ? bodyHeight : bodyHeight - Gap - gearHeight);
            Backpack = new Rect(x + gridWidth + Gap, top, gridWidth, bodyHeight);
            Equipped = _wide ? new Rect(Backpack.xMax + Gap, top, gearWidth, gearHeight) :
                              new Rect(x, Vicinity.yMax + Gap, gearWidth, gearHeight);
            FooterRule = new Rect(x, Backpack.yMax + 11f, groupWidth, 1f);
            Footer = new Rect(x, Backpack.yMax + 14f, groupWidth, 29f);
        }

        internal Rect LocalGrid { get { return new Rect(Padding, PanelHead, 6f * Cell, 6f * Cell); } }
        internal Rect Grid { get { return Offset(LocalGrid, Backpack.position); } }
        internal Rect LocalViewport
        {
            get { return new Rect(Padding, PanelHead, 6f * Cell, Mathf.Max(1f, Vicinity.height - PanelHead - Padding)); }
        }
        internal Rect LocalScrollbar { get { return new Rect(16f + 6f * Cell, PanelHead, 8f, LocalViewport.height); } }

        internal Rect CellRect(int x, int y, int width, int height)
        {
            return new Rect(x * Cell, y * Cell, width * Cell - 2f, height * Cell - 2f);
        }

        internal Rect EquipmentSlot(int slot, bool large)
        {
            float width = _wide ? 4f * Cell : 6f * Cell;
            if (_wide && slot == 0) { return new Rect(Padding, PanelHead, width, 1.92f * Cell); }
            if (_wide && slot == 1) { return new Rect(Padding, PanelHead + 2f * Cell, width, 1.34f * Cell); }
            if (!_wide && slot == 0) { return new Rect(Padding, PanelHead, 3.75f * Cell, Cell - 2f); }
            if (!_wide && slot == 1) { return new Rect(Padding + 3.75f * Cell + 3f, PanelHead, 2.25f * Cell - 3f, Cell - 2f); }
            float third = width / 3f;
            float top = PanelHead + (_wide ? 3.46f : 1.03f) * Cell;
            return new Rect(Padding + (slot - 2) * third, top, (large && slot == 3 ? 2f : 1f) * third - 3f,
                (_wide ? 1.52f : 1.15f) * Cell);
        }

        internal static Rect Offset(Rect rect, Vector2 by)
        {
            rect.position += by;
            return rect;
        }
    }
}

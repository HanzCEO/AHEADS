using UnityEngine;

namespace MissionGunner
{
    internal struct MagazineHudLayout
    {
        // The cropped magazine silhouette uses the same horizontal stretch as Magazine Nextgen.
        private const float IconAspect = (91f / 229f) * ((43f / 51f) / (128f / 256f));
        private readonly int _count;
        private readonly int _columns;
        private readonly float _height;
        private readonly float _width;
        private readonly float _gap;
        private readonly float _firstRowY;
        internal readonly float Scale;
        internal readonly float Left;
        internal readonly float Right;

        internal static MagazineHudLayout Current(int count)
        {
            var nativeHud = IngameUI.instance;
            bool weaponHudVisible = nativeHud != null && IngameUI.IsVisible() &&
                nativeHud.loadoutElement != null && nativeHud.loadoutElement.activeInHierarchy;
            return new MagazineHudLayout(Screen.safeArea, Screen.width, Screen.height, weaponHudVisible, count);
        }

        internal MagazineHudLayout(Rect safe, int screenWidth, int screenHeight, bool weaponHudVisible, int count)
        {
            if (safe.width <= 0f || safe.height <= 0f) { safe = new Rect(0f, 0f, screenWidth, screenHeight); }
            Scale = Mathf.Clamp(screenHeight / 1080f, 0.75f, 2f);
            _count = Mathf.Max(1, count);
            _height = 36f * Scale;
            _width = _height * IconAspect;
            _gap = 5f * Scale;
            float margin = (weaponHudVisible ? 24f : 4f) * Scale;
            Left = safe.xMin + margin;
            Right = safe.xMax - margin;
            _columns = Mathf.Max(1, Mathf.FloorToInt((Right - Left) / (_width + _gap)));
            _firstRowY = screenHeight - safe.yMin - (weaponHudVisible ? 119f * Scale : _height + margin);
        }

        internal float Top { get { return RowY((_count - 1) / _columns); } }

        internal Rect Icon(int index)
        {
            int row = index / _columns;
            int column = index % _columns;
            int rowCount = Mathf.Min(_count - row * _columns, _columns);
            float x = Right - _width - (rowCount - 1 - column) * (_width + _gap);
            return new Rect(x, RowY(row), _width, _height);
        }

        private float RowY(int row) { return _firstRowY - row * (_height + _gap); }
    }
}

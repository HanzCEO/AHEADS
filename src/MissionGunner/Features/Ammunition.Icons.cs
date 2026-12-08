using UnityEngine;

namespace MissionGunner
{
    internal static partial class Ammunition
    {
        private enum MagazineStatus { Full, Selected, Partial, Empty }

        private const int IconWidth = 24;
        private const int IconHeight = 36;
        private static readonly Texture2D[] MagazineIcons = new Texture2D[4];
        private static readonly Color[] MagazineColors =
        {
            Color.white, new Color32(62, 146, 255, 255), new Color32(255, 219, 54, 255), Color.black
        };

        // Side profile of a curved box magazine, drawn from its feed lips down to the floorplate.
        private static readonly Vector2[] MagazineProfile =
        {
            new Vector2(5, 2), new Vector2(8, 2), new Vector2(9, 4), new Vector2(14, 3),
            new Vector2(16, 5), new Vector2(15, 10), new Vector2(15, 15), new Vector2(16, 21),
            new Vector2(18, 26), new Vector2(20, 29), new Vector2(22, 30), new Vector2(23, 33),
            new Vector2(11, 35), new Vector2(9, 32), new Vector2(10, 31), new Vector2(7, 26),
            new Vector2(5, 21), new Vector2(4, 16), new Vector2(4, 10), new Vector2(3, 7)
        };

        private static readonly Vector2[] MagazineBody =
        {
            new Vector2(6, 3), new Vector2(7, 3), new Vector2(8, 5), new Vector2(14, 4),
            new Vector2(15, 5), new Vector2(14, 10), new Vector2(14, 15), new Vector2(15, 21),
            new Vector2(17, 26), new Vector2(19, 29), new Vector2(11, 31), new Vector2(8, 26),
            new Vector2(6, 21), new Vector2(5, 16), new Vector2(5, 10), new Vector2(4, 7)
        };

        private static readonly Vector2[] MagazineFloorplate =
        {
            new Vector2(10, 32), new Vector2(21, 30), new Vector2(22, 32), new Vector2(12, 34)
        };

        private static readonly Vector2[] MagazineRib =
        {
            new Vector2(8, 10), new Vector2(9.5f, 10), new Vector2(10, 17), new Vector2(11, 22),
            new Vector2(14, 28), new Vector2(12.5f, 28.5f), new Vector2(9.5f, 22.5f), new Vector2(8.5f, 17)
        };

        private static Texture2D MagazineIcon(MagazineStatus status)
        {
            int index = (int)status;
            if (MagazineIcons[index] != null) { return MagazineIcons[index]; }

            const int resolution = 3;
            const int width = IconWidth * resolution;
            const int height = IconHeight * resolution;
            var pixels = new Color32[width * height];
            Color fill = MagazineColors[index];
            Color rim = status == MagazineStatus.Empty ? new Color32(154, 162, 170, 255) : new Color32(16, 20, 25, 255);
            Color detail = Color.Lerp(fill, rim, 0.24f);

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    var point = new Vector2((x + 0.5f) / resolution, (height - y - 0.5f) / resolution);
                    if (!Inside(MagazineProfile, point)) { continue; }
                    Color color = rim;
                    if (Inside(MagazineBody, point)) { color = Inside(MagazineRib, point) ? detail : fill; }
                    else if (Inside(MagazineFloorplate, point)) { color = detail; }
                    pixels[y * width + x] = color;
                }
            }

            var texture = new Texture2D(width, height, TextureFormat.RGBA32, true)
            {
                name = "Mission Gunner Magazine - " + status,
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            texture.SetPixels32(pixels);
            texture.Apply(true, true);
            MagazineIcons[index] = texture;
            return texture;
        }

        private static bool Inside(Vector2[] profile, Vector2 point)
        {
            bool inside = false;
            for (int i = 0, previous = profile.Length - 1; i < profile.Length; previous = i++)
            {
                Vector2 a = profile[previous];
                Vector2 b = profile[i];
                if ((a.y > point.y) != (b.y > point.y) &&
                    point.x < a.x + (b.x - a.x) * (point.y - a.y) / (b.y - a.y))
                {
                    inside = !inside;
                }
            }
            return inside;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace MissionGunner
{
    internal static partial class Ammunition
    {
        private const string MagazineAsset = "MissionGunner.MagazineNextgenSilhouette.png";
        // Magazine Nextgen displays its 128 x 256 texture in a 43 x 51 UI rectangle.
        private const float NextgenDisplayAspectScale = (43f / 51f) / (128f / 256f);
        private static readonly Color32 SelectedColor = new Color32(62, 146, 255, 255);
        private static readonly Color32 PartialColor = new Color32(255, 219, 54, 255);
        private static readonly Color32 EmptyColor = new Color32(0, 0, 0, 51);
        private static readonly List<RawImage> MagazineImages = new List<RawImage>();
        private static RectTransform _magazineCanvas;
        private static Texture2D _magazineSilhouette;

        internal static void HideHud()
        {
            if (_magazineCanvas != null) { _magazineCanvas.gameObject.SetActive(false); }
        }

        internal static void DestroyHud()
        {
            if (_magazineCanvas != null) { Object.Destroy(_magazineCanvas.gameObject); }
            if (_magazineSilhouette != null) { Object.Destroy(_magazineSilhouette); }
            _magazineCanvas = null;
            _magazineSilhouette = null;
            MagazineImages.Clear();
        }

        private static void ShowMagazineHud(MagazinePack pack, int capacity, int startingReserve, int reserve)
        {
            if (_magazineCanvas == null) { CreateMagazineHud(); }

            int count = pack != null ? pack.Count : MagazinePack.DisplayCount(capacity, startingReserve, reserve);
            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            float height = 36f * scale;
            float width = height * _magazineSilhouette.width / _magazineSilhouette.height * NextgenDisplayAspectScale;
            float step = width + 5f * scale;
            Rect safe = Screen.safeArea;
            if (safe.width <= 0f || safe.height <= 0f) { safe = new Rect(0f, 0f, Screen.width, Screen.height); }

            var nativeHud = IngameUI.instance;
            bool weaponHudVisible = nativeHud != null && IngameUI.IsVisible() &&
                nativeHud.loadoutElement != null && nativeHud.loadoutElement.activeInHierarchy;
            float sideMargin = (weaponHudVisible ? 24f : 4f) * scale;
            float bottomOffset = weaponHudVisible ? 119f * scale : height + sideMargin;
            int columns = Mathf.Max(1, Mathf.FloorToInt((safe.width - 2f * sideMargin) / step));
            float right = safe.xMax - sideMargin;
            float y = Screen.height - safe.yMin - bottomOffset;

            while (MagazineImages.Count < count)
            {
                var icon = TacticalOverlay.Node(_magazineCanvas, "Magazine").gameObject.AddComponent<RawImage>();
                // Magazine Nextgen also tints a RawImage through Unity's default UI shader.
                icon.texture = _magazineSilhouette;
                icon.raycastTarget = false;
                MagazineImages.Add(icon);
            }

            for (int offset = 0; offset < count; offset++)
            {
                var icon = MagazineImages[offset];
                int column = offset % columns;
                int row = offset / columns;
                int rowCount = Math.Min(count - row * columns, columns);
                float x = right - width - (rowCount - 1 - column) * step;
                TacticalOverlay.Place(icon.rectTransform, new Rect(x, y - row * (height + 5f * scale), width, height));

                Color color = SelectedColor;
                if (offset != (pack != null ? pack.Selected : 0))
                {
                    int rounds = pack != null ? pack.RoundsAt(offset) :
                        MagazinePack.DisplayRounds(capacity, reserve, offset - 1);
                    if (rounds == 0) { color = EmptyColor; }
                    else if (rounds >= capacity) { color = Color.white; }
                    else { color = PartialColor; }
                }
                icon.color = color;
                icon.gameObject.SetActive(true);
            }
            for (int offset = count; offset < MagazineImages.Count; offset++)
            {
                MagazineImages[offset].gameObject.SetActive(false);
            }
            _magazineCanvas.gameObject.SetActive(true);
        }

        private static void CreateMagazineHud()
        {
            byte[] png;
            using (var stream = typeof(Ammunition).Assembly.GetManifestResourceStream(MagazineAsset))
            using (var reader = new BinaryReader(stream))
            {
                png = reader.ReadBytes((int)stream.Length);
            }

            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, true)
            {
                name = "Magazine Nextgen Silhouette",
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            if (!texture.LoadImage(png, true))
            {
                Object.Destroy(texture);
                throw new InvalidDataException("Could not decode the magazine silhouette.");
            }
            _magazineSilhouette = texture;

            var go = new GameObject("MissionGunner.Magazines", typeof(RectTransform), typeof(Canvas));
            go.SetActive(false);
            Object.DontDestroyOnLoad(go);
            var canvas = go.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = HudLayers.CommandPaletteOrder - 1;
            _magazineCanvas = (RectTransform)go.transform;
        }
    }
}

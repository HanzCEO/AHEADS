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
        private static readonly Color32 SelectedColor = new Color32(62, 146, 255, 255);
        private static readonly Color32 PartialColor = new Color32(255, 219, 54, 255);
        private static readonly Color32 EmptyColor = new Color32(0, 0, 0, 51);
        private static readonly List<RawImage> MagazineImages = new List<RawImage>();
        private static RectTransform _magazineCanvas;
        private static Texture2D _magazineSilhouette;
        private static Sprite _magazineSprite;

        internal static void HideHud()
        {
            if (_magazineCanvas != null) { _magazineCanvas.gameObject.SetActive(false); }
        }

        internal static void DestroyHud()
        {
            if (_magazineCanvas != null) { Object.Destroy(_magazineCanvas.gameObject); }
            if (_magazineSilhouette != null) { Object.Destroy(_magazineSilhouette); }
            if (_magazineSprite != null) { Object.Destroy(_magazineSprite); }
            _magazineCanvas = null;
            _magazineSilhouette = null;
            _magazineSprite = null;
            MagazineImages.Clear();
        }

        /// <summary>The same silhouette the HUD draws, as a sprite for menus and the inventory grid.</summary>
        internal static Sprite MagazineSprite()
        {
            if (_magazineSprite != null) { return _magazineSprite; }
            var texture = MagazineTexture();
            if (texture == null) { return null; }
            _magazineSprite = Sprite.Create(texture, new Rect(0f, 0f, texture.width, texture.height),
                Vector2.one * 0.5f, 100f, 0, SpriteMeshType.FullRect);
            _magazineSprite.hideFlags = HideFlags.HideAndDontSave;
            return _magazineSprite;
        }

        private static Texture2D MagazineTexture()
        {
            if (_magazineSilhouette != null) { return _magazineSilhouette; }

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
            return _magazineSilhouette;
        }

        private static void ShowMagazineHud(MagazinePack pack, int count, int capacity, int reserve)
        {
            if (_magazineCanvas == null) { CreateMagazineHud(); }

            var layout = MagazineHudLayout.Current(count);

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
                TacticalOverlay.Place(icon.rectTransform, layout.Icon(offset));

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
            if (_magazineCanvas != null) { return; }
            // The texture loads first, so a decode failure leaves no half-built canvas behind.
            MagazineTexture();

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

using UnityEngine;
using UnityEngine.UI;

namespace MissionGunner
{
    /// <summary>Shared translucent surfaces and typography for the in-match menus.</summary>
    internal sealed class TacticalOverlay
    {
        internal static readonly Color32 Accent = new Color32(239, 180, 113, 255);
        internal static readonly Color32 Paper = new Color32(245, 242, 233, 255);
        internal static readonly Color32 Muted = new Color32(192, 200, 198, 255);
        internal static readonly Color32 Hairline = new Color32(220, 228, 223, 52);
        internal static readonly Color32 Glass = new Color32(16, 22, 25, 174);
        internal static readonly Color32 Well = new Color32(7, 12, 15, 96);
        internal static readonly Color32 Tile = new Color32(63, 72, 72, 115);
        internal static readonly Color32 Hover = new Color32(136, 102, 67, 172);
        internal static readonly Color32 Valid = new Color32(135, 188, 162, 255);
        internal static readonly Color32 Invalid = new Color32(235, 135, 121, 255);

        private static Texture2D _gradient;
        private static Font _fallbackFont;
        private readonly Canvas _canvas;
        private readonly CanvasGroup _group;
        private float _scale = 1f;
        private float _opened;
        internal readonly RectTransform Root;
        internal Rect Safe { get; private set; }

        internal TacticalOverlay(string name, int sortOrder, bool input)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Canvas), typeof(CanvasGroup));
            Root = (RectTransform)go.transform;
            _canvas = go.GetComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = sortOrder;
            _group = go.GetComponent<CanvasGroup>();
            _group.interactable = input;
            _group.blocksRaycasts = input;
            if (input) { go.AddComponent<GraphicRaycaster>(); }
            go.SetActive(false);
        }

        internal void Open()
        {
            _opened = Time.unscaledTime;
            _group.alpha = 0f;
            Root.gameObject.SetActive(true);
        }

        internal bool Update(float designHeight, float minimumWidth)
        {
            float scale = Mathf.Clamp(Mathf.Min(Screen.height / designHeight, Screen.width / minimumWidth), 0.1f, 2f);
            Rect device = Screen.safeArea;
            if (device.width <= 0 || device.height <= 0) { device = new Rect(0, 0, Screen.width, Screen.height); }
            var safe = new Rect(device.x / scale, (Screen.height - device.yMax) / scale,
                                device.width / scale, device.height / scale);
            bool changed = _scale != scale || Safe != safe;
            _scale = scale;
            Safe = safe;
            _canvas.scaleFactor = scale;
            _group.alpha = Mathf.SmoothStep(0f, 1f, (Time.unscaledTime - _opened) / 0.15f);
            return changed;
        }

        internal Vector2 Pointer(Vector2 screen)
        {
            return new Vector2(screen.x / _scale, (Screen.height - screen.y) / _scale);
        }

        internal void Hide() { if (Root != null) { Root.gameObject.SetActive(false); } }
        internal void Destroy() { if (Root != null) { Object.Destroy(Root.gameObject); } }

        internal static RectTransform Node(RectTransform parent, string name)
        {
            var rect = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
            rect.SetParent(parent, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.up;
            return rect;
        }

        internal static void Place(RectTransform rect, Rect bounds)
        {
            Vector2 position = new Vector2(bounds.x, -bounds.y);
            if (rect.anchoredPosition != position) { rect.anchoredPosition = position; }
            if (rect.sizeDelta != bounds.size) { rect.sizeDelta = bounds.size; }
        }

        internal static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
        }

        internal static Image Block(RectTransform parent, string name, Color color, bool raycast = false)
        {
            var graphic = Node(parent, name).gameObject.AddComponent<Image>();
            graphic.color = color;
            graphic.raycastTarget = raycast;
            return graphic;
        }

        internal static RawImage Gradient(RectTransform parent, string name, Color color)
        {
            if (_gradient == null)
            {
                _gradient = new Texture2D(1, 32, TextureFormat.RGBA32, false)
                {
                    hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear, name = "Mission Gunner Glass Gradient"
                };
                var pixels = new Color32[32];
                for (int i = 0; i < pixels.Length; i++)
                {
                    pixels[i] = new Color32(255, 255, 255, (byte)(72 + i * 183 / (pixels.Length - 1)));
                }
                _gradient.SetPixels32(pixels);
                _gradient.Apply(false, true);
            }
            var image = Node(parent, name).gameObject.AddComponent<RawImage>();
            image.texture = _gradient;
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        internal static Text Label(RectTransform parent, string name, int size, Color color,
                                   TextAnchor alignment, bool bold = false)
        {
            var text = Node(parent, name).gameObject.AddComponent<Text>();
            var font = HudStyle.GameFont();
            if (font == null)
            {
                if (_fallbackFont == null) { _fallbackFont = Font.CreateDynamicFontFromOSFont("Segoe UI", 16); }
                font = _fallbackFont;
            }
            text.font = font;
            text.fontSize = size;
            text.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
            text.color = color;
            text.alignment = alignment;
            text.supportRichText = false;
            text.raycastTarget = false;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Truncate;
            return text;
        }

        internal static Text SingleLine(RectTransform parent, string name, int size, Color color,
                                       TextAnchor alignment, bool bold = false)
        {
            var text = Label(parent, name, size, color, alignment, bold);
            text.resizeTextForBestFit = true;
            text.resizeTextMinSize = Mathf.Max(9, size * 2 / 3);
            text.resizeTextMaxSize = size;
            return text;
        }
    }
}

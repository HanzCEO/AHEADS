using UnityEngine;
using UnityEngine.UI;

namespace MissionGunner
{
    /// <summary>Category silhouettes for items whose mods do not supply a Unity sprite.</summary>
    internal static class InventoryIcons
    {
        // Use the same additive shader as Ravenfield's weapon picker. Black contributes no color.
        private const string WeaponIconShader = "UI/Addivite Maskable";
        private static readonly Sprite[] Sprites = new Sprite[5];
        private static Material _weaponMaterial;
        private static Material _fallbackWeaponMaterial;

        internal static Material WeaponMaterial()
        {
            if (_weaponMaterial != null) { return _weaponMaterial; }

            var loadout = LoadoutUi.instance;
            var selection = loadout != null ? loadout.primaryWeaponSelection : null;
            var prefab = selection != null ? selection.weaponEntryPrefab : null;
            var image = prefab != null ? prefab.GetComponentInChildren<Image>(true) : null;
            var native = image != null ? image.material : null;
            if (native != null && native.shader != null && native.shader.name == WeaponIconShader && native.shader.isSupported)
            {
                _weaponMaterial = native;
                return native;
            }

            var shader = Shader.Find(WeaponIconShader);
            if (shader == null || !shader.isSupported) { return null; }
            _fallbackWeaponMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _weaponMaterial = _fallbackWeaponMaterial;
            return _weaponMaterial;
        }

        internal static void ResetWeaponMaterial()
        {
            if (_fallbackWeaponMaterial != null) { Object.Destroy(_fallbackWeaponMaterial); }
            _fallbackWeaponMaterial = null;
            _weaponMaterial = null;
        }

        internal static Sprite ForWeapon(WeaponManager.WeaponSlot slot)
        {
            if (slot == WeaponManager.WeaponSlot.Primary) { return Get(0); }
            if (slot == WeaponManager.WeaponSlot.Secondary) { return Get(1); }
            return Get(slot == WeaponManager.WeaponSlot.LargeGear ? 2 : 3);
        }

        internal static Sprite ForSupply(bool medical) { return Get(medical ? 4 : 3); }

        private static Sprite Get(int kind)
        {
            if (Sprites[kind] != null) { return Sprites[kind]; }
            var pixels = new Color32[64 * 48];
            var body = new Color32(191, 198, 190, 255);
            var shade = new Color32(109, 124, 122, 255);
            switch (kind)
            {
                case 0:
                    Paint(pixels, body, 4, 25, 11, 31, 34, 30, 35, 28, 52, 28, 52, 26, 61, 26, 61, 24,
                        46, 24, 43, 22, 36, 22, 34, 12, 27, 12, 26, 21, 23, 21, 21, 15, 16, 15, 17, 23, 4, 19);
                    Paint(pixels, shade, 29, 30, 31, 35, 38, 35, 40, 30);
                    break;
                case 1:
                    Paint(pixels, body, 13, 26, 15, 33, 51, 33, 53, 29, 51, 24, 31, 24, 27, 12, 15, 12, 18, 26);
                    Paint(pixels, shade, 16, 29, 52, 29, 51, 26, 15, 26);
                    break;
                case 2:
                    Paint(pixels, shade, 13, 13, 13, 32, 19, 39, 45, 39, 51, 31, 51, 13, 46, 9, 18, 9);
                    Paint(pixels, body, 17, 14, 17, 29, 23, 34, 41, 34, 47, 29, 47, 14, 42, 11, 22, 11);
                    Paint(pixels, shade, 21, 18, 43, 18, 43, 25, 21, 25);
                    break;
                default:
                    Paint(pixels, shade, 16, 11, 13, 16, 13, 33, 17, 37, 47, 37, 51, 32, 51, 15, 46, 11);
                    Paint(pixels, body, 18, 13, 16, 17, 16, 31, 20, 34, 44, 34, 48, 30, 48, 17, 44, 13);
                    if (kind == 4)
                    {
                        var cross = new Color32(138, 84, 60, 255);
                        Paint(pixels, cross, 29, 16, 35, 16, 35, 31, 29, 31);
                        Paint(pixels, cross, 24, 21, 40, 21, 40, 27, 24, 27);
                    }
                    else { Paint(pixels, shade, 21, 23, 43, 23, 43, 26, 21, 26); }
                    break;
            }
            var texture = new Texture2D(64, 48, TextureFormat.RGBA32, false)
            {
                name = "Mission Gunner Item Silhouette", hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp
            };
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            var sprite = Sprite.Create(texture, new Rect(0f, 0f, 64f, 48f), Vector2.one * 0.5f, 100f,
                0, SpriteMeshType.FullRect);
            sprite.hideFlags = HideFlags.HideAndDontSave;
            Sprites[kind] = sprite;
            return sprite;
        }

        private static void Paint(Color32[] pixels, Color32 color, params int[] vertices)
        {
            for (int y = 0; y < 48; y++)
            {
                for (int x = 0; x < 64; x++)
                {
                    bool inside = false;
                    for (int i = 0, j = vertices.Length - 2; i < vertices.Length; j = i, i += 2)
                    {
                        int a = vertices[i + 1];
                        int b = vertices[j + 1];
                        if ((a > y) != (b > y) && x < vertices[i] + (vertices[j] - vertices[i]) * (y - a) / (float)(b - a))
                        {
                            inside = !inside;
                        }
                    }
                    if (inside) { pixels[y * 64 + x] = color; }
                }
            }
        }
    }
}

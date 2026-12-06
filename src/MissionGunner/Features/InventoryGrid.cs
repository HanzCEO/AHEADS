using System.Collections.Generic;

namespace MissionGunner
{
    internal sealed class InventoryStack
    {
        internal InventoryItemDefinition Item;
        internal WeaponManager.WeaponEntry Weapon;
        internal Inventory.Ammo Ammo;
        internal int Quantity = 1;
        internal int X;
        internal int Y;
        internal bool Rotated;

        internal int Width { get { return Item != null ? Item.Width : Weapon.slot == WeaponManager.WeaponSlot.Primary ? 4 : 2; } }
        internal int Height { get { return Item != null ? Item.Height : Weapon.slot == WeaponManager.WeaponSlot.LargeGear ? 2 : 1; } }
        internal int Columns { get { return Rotated ? Height : Width; } }
        internal int Rows { get { return Rotated ? Width : Height; } }
    }

    internal sealed class InventoryGrid
    {
        internal const int Columns = 6;
        internal const int Rows = 6;
        internal readonly List<InventoryStack> Stacks = new List<InventoryStack>();

        internal bool TryAdd(InventoryStack stack)
        {
            int remaining = stack.Quantity;
            if (stack.Item != null)
            {
                foreach (var stored in Stacks)
                {
                    if (stored.Item != stack.Item) { continue; }
                    remaining = System.Math.Max(0, remaining - (stack.Item.MaxStack - stored.Quantity));
                    if (remaining == 0) { break; }
                }
            }

            // Reserve a cell before changing any existing stacks. Full pickups either fit or leave
            // the original stack and the player's backpack intact.
            if (remaining > 0 && !FindSpace(stack)) { return false; }

            if (stack.Item != null)
            {
                foreach (var stored in Stacks)
                {
                    if (stored.Item != stack.Item) { continue; }
                    int transfer = System.Math.Min(stack.Quantity, stack.Item.MaxStack - stored.Quantity);
                    stored.Quantity += transfer;
                    stack.Quantity -= transfer;
                    if (stack.Quantity == 0) { return true; }
                }
            }
            Stacks.Add(stack);
            return true;
        }

        private bool FindSpace(InventoryStack stack)
        {
            for (int orientation = 0; orientation < 2; orientation++)
            {
                for (int y = 0; y < Rows; y++)
                {
                    for (int x = 0; x < Columns; x++)
                    {
                        if (TryPlace(stack, x, y, orientation == 1)) { return true; }
                    }
                }
                if (stack.Width == stack.Height) { break; }
            }
            return false;
        }

        internal bool TryPlace(InventoryStack stack, int x, int y, bool rotated)
        {
            int width = rotated ? stack.Height : stack.Width;
            int height = rotated ? stack.Width : stack.Height;
            if (x < 0 || y < 0 || x + width > Columns || y + height > Rows) { return false; }
            foreach (var other in Stacks)
            {
                if (other != stack && x < other.X + other.Columns && x + width > other.X &&
                    y < other.Y + other.Rows && y + height > other.Y) { return false; }
            }
            stack.X = x;
            stack.Y = y;
            stack.Rotated = rotated;
            return true;
        }
    }
}

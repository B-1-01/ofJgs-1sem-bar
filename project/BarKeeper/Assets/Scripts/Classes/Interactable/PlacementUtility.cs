using Unity.Netcode;
using UnityEngine;

public static class PlacementUtility
{
    public static IPlacementTarget ResolveTarget(Collider hitCollider)
    {
        if (hitCollider == null)
            return null;

        // Direct target first so child slots (e.g. keg/peanut slot) beat the machine body
        IPlacementTarget direct = hitCollider.GetComponentInParent<IPlacementTarget>();
        if (direct != null)
            return direct;

        PickupItem hitItem = hitCollider.GetComponentInParent<PickupItem>();
        if (hitItem != null && hitItem.IsSpawned)
        {
            ShelfSection shelf = ShelfSection.FindSectionContaining(hitItem);
            if (shelf != null)
                return shelf;

            StationIngredientSlot slot = StationIngredientSlot.FindSlotContaining(hitItem);
            if (slot != null)
                return slot;

            CocktailIngredientRack rack = CocktailIngredientRack.FindRackContaining(hitItem);
            if (rack != null)
                return rack;
        }

        // Fallback for machines where the placement target sits on a child object (e.g. PeanutsStation)
        NetworkObject netObj = hitCollider.GetComponentInParent<NetworkObject>();
        if (netObj != null)
        {
            IPlacementTarget[] childTargets = netObj.GetComponentsInChildren<IPlacementTarget>();
            for (int i = 0; i < childTargets.Length; i++)
            {
                // Ingredient slots/racks require aiming at their own collider directly
                if (childTargets[i] is not StationIngredientSlot && childTargets[i] is not CocktailIngredientRack)
                    return childTargets[i];
            }
        }

        return null;
    }

    public static float GetBottomOffset(PickupItem item)
    {
        if (item == null)
            return 0f;

        MeshFilter[] filters = item.GetComponentsInChildren<MeshFilter>();
        float minLocalY = float.MaxValue;

        for (int i = 0; i < filters.Length; i++)
        {
            MeshFilter mf = filters[i];
            if (mf == null || mf.sharedMesh == null)
                continue;

            Bounds b = mf.sharedMesh.bounds;
            Vector3 minInItem = item.transform.InverseTransformPoint(
                mf.transform.TransformPoint(new Vector3(0f, b.min.y, 0f)));
            minLocalY = Mathf.Min(minLocalY, minInItem.y);
        }

        if (minLocalY < float.MaxValue)
            return Mathf.Max(0f, -minLocalY * Mathf.Abs(item.transform.lossyScale.y));

        Renderer r = item.GetComponentInChildren<Renderer>();
        return r != null ? Mathf.Max(0f, r.bounds.extents.y) : 0f;
    }
}

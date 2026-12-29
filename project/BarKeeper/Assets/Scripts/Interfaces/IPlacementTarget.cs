using UnityEngine;

public interface IPlacementTarget
{
    bool CanAcceptHeldItem(PickupItem item);
    bool TryGetPreview(PickupItem item, out GameObject previewSource, out Vector3 worldPos, out Quaternion worldRot);
    void RequestPlaceHeldItem(FPSPlayerController player);
}

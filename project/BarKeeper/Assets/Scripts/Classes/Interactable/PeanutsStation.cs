using System;
using Unity.Netcode;
using UnityEngine;

public class PeanutsStation : Interactable
{
    [Header("Dispenser Setup")]
    [SerializeField] private Transform bowlRestPoint;
    [Min(0.05f)]
    [SerializeField] private float detectionRadius = 0.35f;
    [Min(1f)]
    [SerializeField] private float dispenseAmountGrams = 100f;

    public Transform BowlRestPoint => bowlRestPoint;
    public float DispenseAmountGrams => dispenseAmountGrams;

    public event Action<PeanutsStation, PeanutBowl, float> PeanutsDispensed;

    // Bowl Placement

    public bool CanAcceptBowl(PickupItem item)
    {
        if (!IsSpawned || bowlRestPoint == null)
            return false;

        if (item is not PeanutBowl bowl || !bowl.IsSpawned || !bowl.CanPrepare)
            return false;

        return FindBowlOnRestPoint() == null;
    }

    public bool TryGetBowlPlacementPose(PickupItem item, out Vector3 worldPos, out Quaternion worldRot)
    {
        worldPos = Vector3.zero;
        worldRot = Quaternion.identity;

        if (!CanAcceptBowl(item))
            return false;

        float bottomOffset = GetBottomOffset(item);
        worldPos = bowlRestPoint.position + bowlRestPoint.up * bottomOffset;
        worldRot = bowlRestPoint.rotation;
        return true;
    }

    public void RequestPlaceBowl(FPSPlayerController player)
    {
        if (!IsSpawned || player == null || !player.HasHeldItem)
            return;

        if (!CanAcceptBowl(player.CurrentlyHeldItem))
            return;

        RequestPlaceBowlRpc(player.NetworkObjectId, player.CurrentlyHeldItem.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestPlaceBowlRpc(ulong playerNetworkObjectId, ulong bowlNetworkObjectId, RpcParams rpcParams = default)
    {
        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerNetworkObjectId, out NetworkObject playerNetObj))
            return;

        FPSPlayerController player = playerNetObj.GetComponent<FPSPlayerController>();
        if (player == null || player.OwnerClientId != senderId)
            return;

        float maxRange = player.InteractRange;
        float sqrDist = (player.transform.position - transform.position).sqrMagnitude;
        if (sqrDist > (maxRange * maxRange) + 2f)
            return;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(bowlNetworkObjectId, out NetworkObject bowlNetObj))
            return;

        PeanutBowl bowl = bowlNetObj.GetComponent<PeanutBowl>();
        if (bowl == null || !bowl.IsHeldBy(senderId))
            return;

        if (!TryGetBowlPlacementPose(bowl, out Vector3 placePos, out Quaternion placeRot))
            return;

        bowl.ServerPlaceAt(placePos, placeRot, makeKinematic: true);
    }

    private static float GetBottomOffset(PickupItem item)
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

    // Interaction

    public override bool CanInteract(FPSPlayerController player)
    {
        return IsSpawned && player != null && !player.HasHeldItem;
    }

    public override void Interact(FPSPlayerController player)
    {
        if (!CanInteract(player))
            return;

        RequestDispenseRpc(player.NetworkObjectId);
    }

    // Server Dispense

    [Rpc(SendTo.Server)]
    private void RequestDispenseRpc(ulong playerNetworkObjectId, RpcParams rpcParams = default)
    {
        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerNetworkObjectId, out NetworkObject playerNetObj))
            return;

        FPSPlayerController player = playerNetObj.GetComponent<FPSPlayerController>();
        if (player == null || player.OwnerClientId != senderId || player.HasHeldItem)
            return;

        float maxRange = player.InteractRange;
        float sqrDist = (player.transform.position - transform.position).sqrMagnitude;
        if (sqrDist > (maxRange * maxRange) + 2f)
            return;

        PeanutBowl bowl = FindBowlOnRestPoint();
        if (bowl == null)
        {
            Debug.Log("[PeanutsStation] No bowl detected on rest point.", this);
            return;
        }

        if (!bowl.CanPrepare)
        {
            Debug.Log("[PeanutsStation] Bowl is dirty or unavailable.", this);
            return;
        }

        if (bowl.IsFull)
        {
            Debug.Log("[PeanutsStation] Bowl is already full.", this);
            return;
        }

        float addedGrams = bowl.ServerAddPeanuts(dispenseAmountGrams);
        if (addedGrams <= 0f)
            return;

        Debug.Log(
            $"[PeanutsStation] Dispensed {addedGrams:0.##}g peanuts into '{bowl.ObjectName}' " +
            $"({bowl.PeanutAmountGrams:0.##}/{bowl.MaxPeanutsGrams:0.##}g).",
            this);

        PeanutsDispensed?.Invoke(this, bowl, addedGrams);
    }

    private PeanutBowl FindBowlOnRestPoint()
    {
        if (bowlRestPoint == null)
            return null;

        Collider[] hits = Physics.OverlapSphere(bowlRestPoint.position, detectionRadius);
        PeanutBowl closestBowl = null;
        float closestSqrDist = float.MaxValue;

        for (int i = 0; i < hits.Length; i++)
        {
            PeanutBowl bowl = hits[i].GetComponentInParent<PeanutBowl>();
            if (bowl == null || !bowl.IsSpawned || bowl.IsHeld || bowl.IsBeingConsumed)
                continue;

            float sqrDist = (bowl.transform.position - bowlRestPoint.position).sqrMagnitude;
            if (sqrDist < closestSqrDist)
            {
                closestSqrDist = sqrDist;
                closestBowl = bowl;
            }
        }

        return closestBowl;
    }

    // Gizmos

    private void OnDrawGizmosSelected()
    {
        if (bowlRestPoint == null)
            return;

        Gizmos.color = new Color(0.85f, 0.65f, 0.25f, 0.35f);
        Gizmos.DrawSphere(bowlRestPoint.position, detectionRadius);
        Gizmos.color = new Color(0.85f, 0.65f, 0.25f, 0.9f);
        Gizmos.DrawWireSphere(bowlRestPoint.position, detectionRadius);
    }
}

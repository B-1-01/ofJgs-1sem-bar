using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using Unity.VisualScripting;
using UnityEngine;

public enum BarDayState
{
    Preparation,
    Open,
    Closing,
    DayEnded
}

/// <summary>
/// Synchronized totals recorded during a bar shift for the end-of-shift summary.
/// </summary>
[Serializable]
public struct ShiftStats : INetworkSerializable, IEquatable<ShiftStats>
{
    public int DayNumber;
    public float MoneyEarned;
    public int CompletedOrders;
    public int FailedOrders;
    public bool IsFinalized;

    public ShiftStats(int dayNumber, float moneyEarned, int completedOrders, int failedOrders, bool isFinalized)
    {
        DayNumber = dayNumber;
        MoneyEarned = moneyEarned;
        CompletedOrders = completedOrders;
        FailedOrders = failedOrders;
        IsFinalized = isFinalized;
    }

    public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
    {
        serializer.SerializeValue(ref DayNumber);
        serializer.SerializeValue(ref MoneyEarned);
        serializer.SerializeValue(ref CompletedOrders);
        serializer.SerializeValue(ref FailedOrders);
        serializer.SerializeValue(ref IsFinalized);
    }

    public bool Equals(ShiftStats other)
    {
        return DayNumber == other.DayNumber &&
               Mathf.Approximately(MoneyEarned, other.MoneyEarned) &&
               CompletedOrders == other.CompletedOrders &&
               FailedOrders == other.FailedOrders &&
               IsFinalized == other.IsFinalized;
    }
}


public class BarDayManager : NetworkBehaviour
{
    [Header("References")]
    [SerializeField] private CustomerSpawner customerSpawner;
    [SerializeField] private DrinkOrderManager orderManager;
    [SerializeField] private BarEconomyManager economyManager;

    [Header("Day Settings")]
    [SerializeField, Min(1)]
    private int startingDay = 1;

    [SerializeField, Min(1f)]
    private float serviceDuration = 1200f;

    [SerializeField, Min(1f)]
    private float closingDuration = 30f;

    private NetworkVariable<int> currentDay = new(1, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private NetworkVariable<BarDayState> currentState = new(BarDayState.Preparation, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private NetworkVariable<double> phaseEndTime = new(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<ShiftStats> shiftStats = new(default, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    private readonly HashSet<int> recordedOrderIds = new();
    private bool isSubscribedToOrderManager;
    private bool isSubscribedToEconomyManager;

    private Coroutine dayCoroutine;
    public int CurrentDay => currentDay.Value;
    public BarDayState CurrentState => currentState.Value;
    public ShiftStats CurrentShiftStats => shiftStats.Value;
    public float ShiftMoneyEarned => shiftStats.Value.MoneyEarned;
    public int ShiftCompletedOrders => shiftStats.Value.CompletedOrders;
    public int ShiftFailedOrders => shiftStats.Value.FailedOrders;
    public bool HasFinalizedShiftStats => shiftStats.Value.IsFinalized;

    /// <summary>
    /// Fired on Host and Clients whenever the synchronized shift statistics change.
    /// </summary>
    public event Action<ShiftStats> ShiftStatsChanged;

    /// <summary>
    /// Fired on Host and Clients when a shift finishes and final statistics are ready for the end screen.
    /// </summary>
    public event Action<ShiftStats> ShiftEnded;

    private bool IsShiftActive =>
        CurrentState == BarDayState.Open ||
        CurrentState == BarDayState.Closing ||
        CurrentState == BarDayState.DayEnded;

    /// <summary>
    /// Checks how much time is remaining.
    /// </summary>
    public float TimeRemaining
    {
        get
        {
            if(!IsSpawned || NetworkManager == null)
            {
                return 0f;
            }

            if(CurrentState != BarDayState.Open && CurrentState != BarDayState.Closing)
            {
                return 0f;
            }

            return Mathf.Max(0f, (float)(phaseEndTime.Value - NetworkManager.ServerTime.Time));
        }
    }

    /// <summary>
    /// Makes sure tha values to start the day are correct.
    /// </summary>
    public override void OnNetworkSpawn()
    {
        if (IsServer)
        {
            currentDay.Value = startingDay;
            currentState.Value = BarDayState.Preparation;
            phaseEndTime.Value = 0;
            recordedOrderIds.Clear();
            shiftStats.Value = new ShiftStats(startingDay, 0f, 0, 0, false);

            if (orderManager == null)
                orderManager = FindFirstObjectByType<DrinkOrderManager>();

            if (economyManager == null)
                economyManager = FindFirstObjectByType<BarEconomyManager>();

            if (orderManager != null)
            {
                orderManager.OrderStatusChanged += HandleOrderStatusChanged;
                isSubscribedToOrderManager = true;
            }
            else
            {
                Debug.LogWarning("[BarDayManager] DrinkOrderManager not found. Failed orders will not be tracked.", this);
            }

            if (economyManager != null)
            {
                economyManager.OrderPaid += HandleOrderPaid;
                isSubscribedToEconomyManager = true;
            }
            else
            {
                Debug.LogWarning("[BarDayManager] BarEconomyManager not found. Money earned will fall back to recipe default prices.", this);
            }

            if (customerSpawner != null)
            {
                customerSpawner.SetSpawningEnabled(false);
            }
        }

        shiftStats.OnValueChanged += HandleShiftStatsChanged;
    }

    public override void OnNetworkDespawn()
    {
        shiftStats.OnValueChanged -= HandleShiftStatsChanged;

        if (isSubscribedToOrderManager && orderManager != null)
        {
            orderManager.OrderStatusChanged -= HandleOrderStatusChanged;
            isSubscribedToOrderManager = false;
        }

        if (isSubscribedToEconomyManager && economyManager != null)
        {
            economyManager.OrderPaid -= HandleOrderPaid;
            isSubscribedToEconomyManager = false;
        }

        recordedOrderIds.Clear();
    }

    /// <summary>
    /// Request to start the day for the Host and Client.
    /// </summary>
    public void RequestStartDay()
    {
        if (!IsSpawned)
        {
            return;
        }

        if (IsServer)
        {
            StartDay();
        }
        else
        {
            RequestStartDayRpc();
        }
    }

    /// <summary>
    /// Request to start the day through a call to the server for the Client.
    /// </summary>
    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void RequestStartDayRpc()
    {
        StartDay();
    }

    /// <summary>
    /// Start the day.
    /// </summary>
    private void StartDay()
    {
        if(!IsServer || currentState.Value != BarDayState.Preparation)
        {
            return;
        }

        if(dayCoroutine != null)
        {
            StopCoroutine(dayCoroutine);
        }

        recordedOrderIds.Clear();
        shiftStats.Value = new ShiftStats(currentDay.Value, 0f, 0, 0, false);

        currentState.Value = BarDayState.Open;

        phaseEndTime.Value = NetworkManager.ServerTime.Time + serviceDuration;

        if(customerSpawner != null)
        {
            customerSpawner.SetSpawningEnabled(true);
        }

        dayCoroutine = StartCoroutine(RunDay());
    }

    /// <summary>
    /// Process of the whole day with waiting for it to end and closing and ending day mechanisms.
    /// </summary>
    private IEnumerator RunDay()
    {
        //Wait for day to end
        while(NetworkManager.ServerTime.Time < phaseEndTime.Value)
        {
            yield return null;
        }

        if (!IsServer)
        {
            yield break;
        }

        currentState.Value = BarDayState.Closing;

        if(customerSpawner != null)
        {
            customerSpawner.SetSpawningEnabled(false);
        }

        phaseEndTime.Value = NetworkManager.ServerTime.Time + closingDuration;

        // Wait for closing to end.
        while(NetworkManager.ServerTime.Time < phaseEndTime.Value)
        {
            yield return null;
        }

        if (!IsServer)
        {
            yield break;
        }

        currentState.Value = BarDayState.DayEnded;
        phaseEndTime.Value = 0;

        Debug.Log($"[BarDayManager] Day ended. Waiting for remaining customers...", this);

        while(customerSpawner != null && !customerSpawner.AreAllCustomersGone)
        {
            yield return null;
        }

        ShiftStats finalStats = shiftStats.Value;
        finalStats.IsFinalized = true;
        shiftStats.Value = finalStats;

        // UI TODO:
        // The shift totals are now finalized: `shiftStats`.
        // `BarDayManager.ShiftEnded` should be triggered on all players when `IsFinalized` = true
        //
        // Summary should display:
        //   - Day: stats.DayNumber
        //   - Money Earned: stats.MoneyEarned
        //   - Completed Orders: stats.CompletedOrders
        //   - Failed Orders: stats.FailedOrders

        currentDay.Value++;
        currentState.Value = BarDayState.Preparation;

        Debug.Log($"[BarDayManager] Preparing Day {currentDay.Value}.", this);

        dayCoroutine = null;
    }

    private void HandleOrderPaid(int orderId, DrinkRecipeDefinition recipe, float payout, float newBalance)
    {
        if (!IsServer || !IsSpawned || !IsShiftActive)
            return;

        if (!recordedOrderIds.Add(orderId))
            return;

        float earned = (float.IsNaN(payout) || float.IsInfinity(payout) || payout < 0f) ? 0f : payout;

        ShiftStats updated = shiftStats.Value;
        updated.MoneyEarned = RoundCurrency(updated.MoneyEarned + earned);
        updated.CompletedOrders++;
        shiftStats.Value = updated;
    }

    private void HandleOrderStatusChanged(int orderId, OrderStatus previousStatus, OrderStatus newStatus)
    {
        if (!IsServer || !IsSpawned || !IsShiftActive)
            return;

        if (newStatus == OrderStatus.Rejected || newStatus == OrderStatus.Cancelled)
        {
            if (!recordedOrderIds.Add(orderId))
                return;

            ShiftStats updated = shiftStats.Value;
            updated.FailedOrders++;
            shiftStats.Value = updated;
            return;
        }

        // Fallback if BarEconomyManager is not present in the scene.
        if (newStatus == OrderStatus.Completed && !isSubscribedToEconomyManager)
        {
            if (!recordedOrderIds.Add(orderId))
                return;

            float fallbackEarned = 0f;
            if (orderManager != null && orderManager.TryGetOrder(orderId, out DrinkOrder order) && order.Recipe != null)
            {
                fallbackEarned = Mathf.Max(0f, order.Recipe.DefaultPrice);
            }

            ShiftStats updated = shiftStats.Value;
            updated.MoneyEarned = RoundCurrency(updated.MoneyEarned + fallbackEarned);
            updated.CompletedOrders++;
            shiftStats.Value = updated;
        }
    }

    private void HandleShiftStatsChanged(ShiftStats previousStats, ShiftStats currentStats)
    {
        ShiftStatsChanged?.Invoke(currentStats);

        if (!previousStats.IsFinalized && currentStats.IsFinalized)
        {
            int totalOrders = currentStats.CompletedOrders + currentStats.FailedOrders;

            Debug.Log(
                $"[ShiftStats] FINAL SUMMARY - Day {currentStats.DayNumber} | " +
                $"Money Earned: {currentStats.MoneyEarned:0.00}€ | " +
                $"Completed Orders: {currentStats.CompletedOrders} | " +
                $"Failed Orders: {currentStats.FailedOrders} | " +
                $"Total Orders: {totalOrders} | " +
                $"Finalized: {currentStats.IsFinalized}",
                this);

            ShiftEnded?.Invoke(currentStats);
            return;
        }

        Debug.Log(
            $"[ShiftStats] Day {currentStats.DayNumber} | " +
            $"Money Earned: {currentStats.MoneyEarned:0.00}€ | " +
            $"Completed Orders: {currentStats.CompletedOrders} | " +
            $"Failed Orders: {currentStats.FailedOrders} | " +
            $"Finalized: {currentStats.IsFinalized}",
            this);
    }

    private static float RoundCurrency(float value)
    {
        return Mathf.Round(value * 100f) / 100f;
    }
}

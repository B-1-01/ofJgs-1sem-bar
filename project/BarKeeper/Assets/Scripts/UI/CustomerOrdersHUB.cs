using UnityEngine;
using System;
using TMPro;
using Unity.Netcode;
using System.Collections.Generic;

public class CustomerOrdersHUB : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private Transform ordersContainer;
    [SerializeField] private CustomerOrderUI orderPrefab;
    [SerializeField] private TMP_Text emptyOrdersText;

    private readonly Dictionary<CustomerNPC, CustomerOrderUI> activeOrders = new();
    private readonly List<CustomerNPC> ordersToRemove = new();

    private void Update()
    {
        if(NetworkManager.Singleton == null || !NetworkManager.Singleton.IsClient)
        {
            ClearOrders();
            UpdateEmptyText();
            return;
        }

        RemoveInactiveOrders();
        AddNewOrders();
        UpdateActiveOrders();
        UpdateEmptyText();
    }

    private bool HasActiveOrder(CustomerNPC customer)
    {
        if(customer == null || !customer.IsSpawned)
            return false;
        
        return customer.CurrentOrderStatus == OrderStatus.Pending || customer.CurrentOrderStatus == OrderStatus.InPreparation;
    }

    private void AddNewOrders()
    {
        if(orderPrefab == null || ordersContainer == null)
            return;
        
        foreach(CustomerNPC customer in CustomerNPC.SpawnedCustomers)
        {
            if(!HasActiveOrder(customer))
                continue;
            
            if(activeOrders.ContainsKey(customer))
                continue;
            
            CustomerOrderUI orderUI = Instantiate(orderPrefab, ordersContainer);
            orderUI.Initialize(customer);
            activeOrders.Add(customer, orderUI);
        }
    }

    private void UpdateActiveOrders()
    {
        foreach(CustomerOrderUI orderUI in activeOrders.Values)
        {
            if(orderUI != null)
                orderUI.Refresh();
        }
    }

    private void RemoveInactiveOrders()
    {
        ordersToRemove.Clear();

        foreach (var entry in activeOrders)
        {
            if (!HasActiveOrder(entry.Key))
            {
                ordersToRemove.Add(entry.Key);
            }
        }

        foreach (CustomerNPC customer in ordersToRemove)
        {
            if (activeOrders.TryGetValue(customer, out var orderUI))
            {
                if (orderUI != null)
                {
                    orderUI.gameObject.SetActive(false);
                    Destroy(orderUI.gameObject);
                }
            }

            activeOrders.Remove(customer);
        }
    }

    private void UpdateEmptyText()
    {
        if(emptyOrdersText != null)
        {
            emptyOrdersText.gameObject.SetActive(activeOrders.Count == 0);
        }
    }

    private void ClearOrders()
    {
        foreach(CustomerOrderUI orderUI in activeOrders.Values)
        {
            if(orderUI != null)
            {
                orderUI.gameObject.SetActive(false);
                Destroy(orderUI.gameObject);
            }
        }

        activeOrders.Clear();
        ordersToRemove.Clear();
    }

    private void OnDisable()
    {
        ClearOrders();
    }
}

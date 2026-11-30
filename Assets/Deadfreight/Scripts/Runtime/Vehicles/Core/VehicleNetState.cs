using System;
using Unity.Netcode;
using UnityEngine;

namespace Deadfreight.Vehicles
{
    /// <summary>
    /// Vehicle values every machine needs for visuals, synced as ONE network variable.
    /// The server builds it during the physics step; modules read it in Present().
    /// Add fields here when a new module has something clients must see (e.g. engine RPM).
    /// </summary>
    public struct VehicleNetState : INetworkSerializable, IEquatable<VehicleNetState>
    {
        /// <summary>Front axle angle in degrees.</summary>
        public float SteerAngle;

        /// <summary>Brake amount 0..1.</summary>
        public float Brake;

        /// <summary>Brake lights on (VehicleLights decides: braking, reversing, slowing in a drift).</summary>
        public bool BrakeLights;

        /// <summary>Headlights (and tail lights) on.</summary>
        public bool Headlights;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref SteerAngle);
            serializer.SerializeValue(ref Brake);
            serializer.SerializeValue(ref BrakeLights);
            serializer.SerializeValue(ref Headlights);
        }

        public bool Equals(VehicleNetState other) =>
            Mathf.Approximately(SteerAngle, other.SteerAngle) &&
            Mathf.Approximately(Brake, other.Brake) &&
            BrakeLights == other.BrakeLights &&
            Headlights == other.Headlights;

        public override bool Equals(object obj) => obj is VehicleNetState other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(SteerAngle, Brake, BrakeLights, Headlights);
    }
}

using System;

namespace WFMotion.Sources
{
    /// <summary>Any source that can deliver device-frame orientation.</summary>
    public interface IPoseSource : IDisposable
    {
        string Name { get; }
        /// <summary>Human readable status shown in the console header.</summary>
        string Detail { get; }
        /// <summary>Raised on the source thread for every decoded orientation.</summary>
        event Action<Quat, double> PoseReceived;
        /// <summary>False when the source is running but degraded (e.g. no data yet).</summary>
        bool Healthy { get; }
        void Start();
        void Stop();
    }
}

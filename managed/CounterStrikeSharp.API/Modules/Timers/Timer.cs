/*
 *  This file is part of CounterStrikeSharp.
 *  CounterStrikeSharp is free software: you can redistribute it and/or modify
 *  it under the terms of the GNU General Public License as published by
 *  the Free Software Foundation, either version 3 of the License, or
 *  (at your option) any later version.
 *
 *  CounterStrikeSharp is distributed in the hope that it will be useful,
 *  but WITHOUT ANY WARRANTY; without even the implied warranty of
 *  MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 *  GNU General Public License for more details.
 *
 *  You should have received a copy of the GNU General Public License
 *  along with CounterStrikeSharp.  If not, see <https://www.gnu.org/licenses/>. *
 */

using System;
using CounterStrikeSharp.API.Core;

namespace CounterStrikeSharp.API.Modules.Timers
{
    [Flags]
    public enum TimerFlags
    {
        REPEAT = (1 << 0), // Timer will repeat until stopped
        STOP_ON_MAPCHANGE = (1 << 1)

    }

    public class Timer : NativeObject
    {
        private readonly TimerFlags _flags;
        private readonly int _referenceId;

        public Timer(float interval, Action callback, TimerFlags? flags = null) : base(IntPtr.Zero)
        {
            _flags = flags ?? 0;

            // Wrapped so that timers sharing a callback do not share a function reference.
            var reference = FunctionReference.Create(() =>
            {
                try
                {
                    callback();
                }
                finally
                {
                    if (!_flags.HasFlag(TimerFlags.REPEAT)) Release();
                }
            });

            _referenceId = reference.Identifier;
            Handle = NativeAPI.CreateTimer(interval, reference, (int)_flags);
        }

        internal bool IsActive { get; private set; } = true;

        internal bool StopsOnMapChange => _flags.HasFlag(TimerFlags.STOP_ON_MAPCHANGE);

        public void Kill()
        {
            // A finished timer is freed natively and its address can be reused by a newer one.
            if (!IsActive) return;

            NativeAPI.KillTimer(Handle);
            Release();
        }

        private void Release()
        {
            IsActive = false;
            FunctionReference.Remove(_referenceId);
        }
    }
}
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ObstacleTimer.DeviceProtocol
{
    // Shared with the net48 USB receiver. The vendor SDK decodes TIMY's
    // 1/10000-second counter into HeartbeatReceived.Time, but truncates it
    // to tenths. Preserve the original counter instead.
    public sealed class TimyUsbClockDecoder
    {
        private readonly StringBuilder pending = new StringBuilder();
        private bool overflow;

        public IEnumerable<string> Append(string chunk)
        {
            var frames = new List<string>();
            foreach (char ch in chunk)
            {
                if (ch == '\r')
                {
                    string raw = pending.ToString();
                    long ignored;
                    if (!overflow && TryParse(raw, out ignored)) frames.Add(raw);
                    pending.Clear(); overflow = false;
                }
                else if (ch != '\n')
                {
                    if (pending.Length < 128 && !overflow) pending.Append(ch);
                    else { pending.Clear(); overflow = true; }
                }
            }
            return frames;
        }

        public static bool TryParse(string raw, out long deviceTimeUs)
        {
            deviceTimeUs = 0;
            string value = raw.TrimEnd('\r', '\n');
            if (!value.StartsWith("TIMY: ", StringComparison.Ordinal)) return false;
            string digits = value.Substring(6);
            if (digits.Length == 0 || digits.Length > 9) return false;
            foreach (char digit in digits) if (digit < '0' || digit > '9') return false;
            long counter;
            if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out counter) || counter >= 864000000) return false;
            deviceTimeUs = counter * 100;
            return true;
        }
    }
}

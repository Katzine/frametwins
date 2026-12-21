using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Xml.Linq;

namespace FrameTwins
{
    internal enum KeeperCriterion { Bitrate, PreferredLocation, Resolution, FrameRate, Duration, FileSize }

    internal sealed class KeeperPriority
    {
        private static readonly KeeperCriterion[] defaultOrder = {
            KeeperCriterion.Bitrate, KeeperCriterion.PreferredLocation, KeeperCriterion.Resolution,
            KeeperCriterion.FrameRate, KeeperCriterion.Duration, KeeperCriterion.FileSize
        };
        internal static readonly KeeperPriority Default = new KeeperPriority(defaultOrder);
        internal readonly ReadOnlyCollection<KeeperCriterion> Order;

        internal KeeperPriority(IEnumerable<KeeperCriterion> criteria)
        {
            // Retain known preferences if a different version added or removed a criterion.
            Order = (criteria ?? Enumerable.Empty<KeeperCriterion>()).Where(defaultOrder.Contains)
                .Concat(defaultOrder).Distinct().ToList().AsReadOnly();
        }

        internal static KeeperPriority Load(XElement settingsRoot)
        {
            string value = settingsRoot == null ? null : (string)settingsRoot.Attribute("keeperPriority");
            if (String.IsNullOrWhiteSpace(value)) return Default;
            var criteria = new List<KeeperCriterion>();
            foreach (string part in value.Split(','))
            {
                string key = part.Trim();
                KeeperCriterion criterion;
                if (Enum.TryParse(key, true, out criterion) && String.Equals(key, criterion.ToString(), StringComparison.OrdinalIgnoreCase))
                    criteria.Add(criterion);
            }
            return new KeeperPriority(criteria);
        }

        internal XAttribute Settings()
        {
            return Order.SequenceEqual(defaultOrder) ? null : new XAttribute("keeperPriority", String.Join(",", Order));
        }

        internal static string Label(KeeperCriterion criterion)
        {
            switch (criterion)
            {
                case KeeperCriterion.Bitrate: return "Bitrate";
                case KeeperCriterion.PreferredLocation: return "Preferred location";
                case KeeperCriterion.Resolution: return "Resolution";
                case KeeperCriterion.FrameRate: return "Frame rate";
                case KeeperCriterion.Duration: return "Video length";
                case KeeperCriterion.FileSize: return "File size";
                default: throw new ArgumentOutOfRangeException("criterion");
            }
        }
    }
}

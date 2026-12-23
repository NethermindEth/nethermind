// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;

namespace Nethermind.Db
{
    public class DbSettings(string name, string path)
    {
        public const string DeletingMarkerFileName = "deleting.marker";

        public string DbName { get; private set; } = name;
        public string DbPath { get; private set; } = path;

        public bool DeleteOnStart { get; set; }
        public bool CanDeleteFolder { get; set; } = true;
        /// <summary>When <c>true</c>, this database will not be registered with the metrics tracker.</summary>
        public bool SkipMetricsTracking { get; set; }

        /// <summary>
        /// When <c>true</c>, a RocksDB repair writes <c>repaired.marker</c> and a later open reports
        /// <see cref="IDbMeta.WasRepairedOnOpen"/> until <see cref="IDbMeta.AcknowledgeRepair"/>.
        /// </summary>
        public bool PersistRepairMarkerUntilAcknowledged { get; set; }

        /// <summary>When <c>true</c>, RocksDB reads this database with io_uring on Linux; other databases are not affected.</summary>
        public bool UseIoUring { get; set; }

        public IMergeOperator? MergeOperator { get; set; }
        public Dictionary<string, IMergeOperator>? ColumnsMergeOperators { get; set; }

        public DbSettings Clone(string name, string path)
        {
            DbSettings settings = (DbSettings)MemberwiseClone();
            settings.DbName = name;
            settings.DbPath = path;
            return settings;
        }

        public DbSettings Clone() => (DbSettings)MemberwiseClone();

        public override string ToString() => $"{DbName}:{DbPath}";
    }
}

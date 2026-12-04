#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Google.Protobuf;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;
using RLProto = OpenRA.Mods.Common.RL;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MatchSyncCacheTest
	{
		[Test]
		public void FullObservationsAreBoundedAndRetainedAsTombstones()
		{
			Log.AddChannel("rl-bridge", "");
			var type = typeof(MatchOutcomeRules).Assembly.GetType("OpenRA.Mods.Common.Traits.MatchState", true);
			var state = RuntimeHelpers.GetUninitializedObject(type);
			var flags = BindingFlags.NonPublic | BindingFlags.Instance;

			var cacheField = type.GetField("SyncStepCache", flags);
			var cacheObject = Activator.CreateInstance(cacheField.FieldType, StringComparer.Ordinal);
			cacheField.SetValue(state, cacheObject);
			var orderField = type.GetField("SyncStepOrder", flags);
			orderField.SetValue(state, new LinkedList<string>());
			var tombstoneField = type.GetField("SyncStepTombstones", flags);
			tombstoneField.SetValue(state, Activator.CreateInstance(tombstoneField.FieldType, StringComparer.Ordinal));

			var cacheMethod = type.GetMethod("CacheSyncStep", flags);
			byte[] payload = new byte[2 * 1024 * 1024];
			for (var i = 0; i < 12; i++)
			{
				var response = new RLProto.AdvanceMatchResponse { Accepted = true, Tick = i, Done = false };
				response.Observations.Add(new RLProto.MatchObservationResponse
				{
					Tick = i,
					Observation = new RLProto.GameObservation
					{
						Tick = i,
						SpatialMap = ByteString.CopyFrom(payload),
					},
				});
				response.Observations.Add(response.Observations[0].Clone());
				cacheMethod.Invoke(state, new object[] { "sync-" + i, $"{i}|{i}", response });
			}

			var size = (long)type.GetField("SyncStepCacheBytes", flags).GetValue(state);
			Assert.That(size, Is.LessThanOrEqualTo(16 * 1024 * 1024));
			Assert.That((int)cacheField.FieldType.GetProperty("Count").GetValue(cacheObject), Is.LessThan(12));
			var tombstones = (System.Collections.IDictionary)tombstoneField.GetValue(state);
			Assert.That(tombstones.Count, Is.GreaterThan(0));
		}
	}
}

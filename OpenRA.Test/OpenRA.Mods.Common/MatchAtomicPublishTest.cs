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
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MatchAtomicPublishTest
	{
		static T Uninitialized<T>() where T : class =>
			(T)RuntimeHelpers.GetUninitializedObject(typeof(T));

		[Test]
		public void FinalSerializationFailureReplacesEverySnapshot()
		{
			Log.AddChannel("rl-bridge", "");
			var assembly = typeof(MatchOutcomeRules).Assembly;
			var stateType = assembly.GetType("OpenRA.Mods.Common.Traits.MatchState", true);
			var playerType = assembly.GetType("OpenRA.Mods.Common.Traits.MatchPlayer", true);
			var state = RuntimeHelpers.GetUninitializedObject(stateType);

			var world = Uninitialized<World>();
			typeof(World).GetField("<WorldTick>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)
				.SetValue(world, 42);
			stateType.GetField("World", BindingFlags.Public | BindingFlags.Instance).SetValue(state, world);

			var players = Array.CreateInstance(playerType, 2);
			for (var i = 0; i < players.Length; i++)
			{
				var player = RuntimeHelpers.GetUninitializedObject(playerType);
				playerType.GetField("PlayerId", BindingFlags.Public | BindingFlags.Instance)
					.SetValue(player, i == 0 ? "A" : "B");
				players.SetValue(player, i);
			}

			stateType.GetField("Players", BindingFlags.Public | BindingFlags.Instance).SetValue(state, players);
			var publish = stateType.GetMethod("PublishLocked", BindingFlags.NonPublic | BindingFlags.Instance);
			var result = (bool)publish.Invoke(state, null);

			Assert.That(result, Is.False);
			Assert.That((bool)stateType.GetField("technical", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(state), Is.True);
			Assert.That((bool)stateType.GetField("done", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(state), Is.True);
			foreach (var player in players)
			{
				var observation = (OpenRA.Mods.Common.RL.GameObservation)playerType
					.GetField("Observation", BindingFlags.Public | BindingFlags.Instance)
					.GetValue(player);
				Assert.That(observation.Tick, Is.EqualTo(42));
				Assert.That(observation.Done, Is.True);
				Assert.That(observation.Result, Is.Empty);
				Assert.That(observation.Unavailable, Is.True);
				Assert.That(observation.UnavailableReason, Is.EqualTo("observation_failed"));
			}
		}
	}
}

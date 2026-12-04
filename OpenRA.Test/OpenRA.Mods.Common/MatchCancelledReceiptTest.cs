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
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;
using RLProto = OpenRA.Mods.Common.RL;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MatchCancelledReceiptTest
	{
		[Test]
		public void TerminalStateRecordsPendingBatchAsCancelled()
		{
			Log.AddChannel("rl-bridge", "");
			var assembly = typeof(MatchOutcomeRules).Assembly;
			var stateType = assembly.GetType("OpenRA.Mods.Common.Traits.MatchState", true);
			var playerType = assembly.GetType("OpenRA.Mods.Common.Traits.MatchPlayer", true);
			var batchType = assembly.GetType("OpenRA.Mods.Common.Traits.PendingCommandBatch", true);
			var flags = BindingFlags.NonPublic | BindingFlags.Instance;

			var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
			typeof(World).GetField("<WorldTick>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)
				.SetValue(world, 42);
			var state = RuntimeHelpers.GetUninitializedObject(stateType);
			stateType.GetField("World", BindingFlags.Public | BindingFlags.Instance).SetValue(state, world);
			stateType.GetField("done", flags).SetValue(state, true);
			stateType.GetField("pendingReceiptsFinalized", flags).SetValue(state, false);

			var player = RuntimeHelpers.GetUninitializedObject(playerType);
			playerType.GetField("PlayerId", BindingFlags.Public | BindingFlags.Instance).SetValue(player, "A");
			var pendingField = playerType.GetField("Pending", BindingFlags.Public | BindingFlags.Instance);
			var pending = Activator.CreateInstance(pendingField.FieldType);
			var receiptsField = playerType.GetField("Receipts", BindingFlags.Public | BindingFlags.Instance);
			var receipts = Activator.CreateInstance(receiptsField.FieldType);
			playerType.GetField("NextReceiptSequence", BindingFlags.Public | BindingFlags.Instance)
				.SetValue(player, 1L);

			var batch = RuntimeHelpers.GetUninitializedObject(batchType);
			batchType.GetField("RequestId", BindingFlags.Public | BindingFlags.Instance).SetValue(batch, "pending-1");
			batchType.GetField("Commands", BindingFlags.Public | BindingFlags.Instance)
				.SetValue(batch, new System.Collections.Generic.List<RLProto.Command>
				{
					new() { Action = RLProto.ActionType.NoOp, ItemType = "x" },
				});
			batchType.GetField("OriginalIndexes", BindingFlags.Public | BindingFlags.Instance)
				.SetValue(batch, new System.Collections.Generic.List<int> { 0 });
			batchType.GetField("SubmittedTick", BindingFlags.Public | BindingFlags.Instance).SetValue(batch, 5);
			pending.GetType().GetMethod("Enqueue").Invoke(pending, new[] { batch });
			pendingField.SetValue(player, pending);
			receiptsField.SetValue(player, receipts);

			var players = Array.CreateInstance(playerType, 1);
			players.SetValue(player, 0);
			stateType.GetField("Players", BindingFlags.Public | BindingFlags.Instance).SetValue(state, players);

			stateType.GetMethod("FinalizePendingReceiptsLocked", flags).Invoke(state, null);
			var receipt = (RLProto.ActionReceipt)receipts.GetType().GetMethod("Peek").Invoke(receipts, null);
			Assert.That(((ICollection)receipts).Count, Is.EqualTo(1));
			Assert.That(receipt.Status, Is.EqualTo("cancelled"));
			Assert.That(receipt.RequestId, Is.EqualTo("pending-1"));
			Assert.That(receipt.QueuedTick, Is.EqualTo(5));
			Assert.That(receipt.AppliedTick, Is.EqualTo(42));
			Assert.That(receipt.Results[0].Reason, Is.EqualTo("match_ended"));
			Assert.That(receipt.Results[0].Index, Is.EqualTo(0));
		}
	}
}

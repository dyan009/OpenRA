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

using NUnit.Framework;
using OpenRA.Mods.Common.Traits;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MatchOutcomeRulesTest
	{
		static MatchOutcome Resolve(WinState a, WinState b, int tick = 10, int maxTicks = 100) =>
			MatchOutcomeRules.Resolve([("A", a), ("B", b)], tick, maxTicks);

		[Test]
		public void VictoryWhenOnePlayerWon()
		{
			var outcome = Resolve(WinState.Won, WinState.Lost);
			Assert.That(outcome.Done, Is.True);
			Assert.That(outcome.Truncated, Is.False);
			Assert.That(outcome.Winner, Is.EqualTo("A"));
			Assert.That(outcome.Reason, Is.EqualTo("victory"));
		}

		[Test]
		public void EliminationWhenOnePlayerLostAndOtherIsUndefined()
		{
			var outcome = Resolve(WinState.Lost, WinState.Undefined);
			Assert.That(outcome.Done, Is.True);
			Assert.That(outcome.Winner, Is.EqualTo("B"));
			Assert.That(outcome.Reason, Is.EqualTo("elimination"));
		}

		[Test]
		public void DrawWhenBothPlayersLost()
		{
			var outcome = Resolve(WinState.Lost, WinState.Lost);
			Assert.That(outcome.Done, Is.True);
			Assert.That(outcome.Winner, Is.Empty);
			Assert.That(outcome.Reason, Is.EqualTo("draw"));
		}

		[Test]
		public void TickLimitIsTruncationNotVictory()
		{
			var outcome = Resolve(WinState.Undefined, WinState.Undefined, tick: 100, maxTicks: 100);
			Assert.That(outcome.Done, Is.True);
			Assert.That(outcome.Truncated, Is.True);
			Assert.That(outcome.Winner, Is.Empty);
			Assert.That(outcome.Reason, Is.EqualTo("tick_limit"));
		}

		[Test]
		public void RunningMatchIsNotDone()
		{
			var outcome = Resolve(WinState.Undefined, WinState.Undefined);
			Assert.That(outcome.Done, Is.False);
		}
	}
}

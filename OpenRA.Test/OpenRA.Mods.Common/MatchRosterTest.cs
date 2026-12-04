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
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MatchRosterTest
	{
		[Test]
		public void AcceptsTwoDistinctPlayers()
		{
			var selected = MatchRoster.Select(["Multi1", "Multi0"], []);
			Assert.That(selected, Is.EqualTo(new[] { "Multi0", "Multi1" }));
		}

		[Test]
		public void RejectsDuplicatePlayers()
		{
			Assert.Throws<InvalidOperationException>(() => MatchRoster.Select(["Multi0", "Multi0"], []));
		}

		[Test]
		public void RejectsPartialSelection()
		{
			Assert.Throws<InvalidOperationException>(() => MatchRoster.Select(["Multi0", "Multi1"], ["Multi0"]));
		}

		[Test]
		public void RejectsUnknownSelection()
		{
			Assert.Throws<InvalidOperationException>(() => MatchRoster.Select(["Multi0", "Multi1"], ["Multi0", "Multi2"]));
		}

		[Test]
		public void AcceptsExactSelection()
		{
			var selected = MatchRoster.Select(["Multi0", "Multi1"], ["Multi1", "Multi0"]);
			Assert.That(selected, Is.EqualTo(new[] { "Multi0", "Multi1" }));
		}
	}
}

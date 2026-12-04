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

using System.Linq;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;
using RLProto = OpenRA.Mods.Common.RL;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MatchRequestRulesTest
	{
		static RLProto.Command NoOp(string item = "") =>
			new() { Action = RLProto.ActionType.NoOp, ItemType = item };

		[Test]
		public void AcceptsBoundedRequest()
		{
			Assert.That(MatchRequestRules.ValidateShape("request-1", [NoOp("x")]), Is.Empty);
		}

		[Test]
		public void RejectsLongRequestId()
		{
			Assert.That(
				MatchRequestRules.ValidateShape(new string('x', MatchRequestRules.MaxRequestIdLength + 1), []),
				Is.EqualTo("request_id_too_long"));
		}

		[Test]
		public void RejectsTooManyCommandsBeforeHashing()
		{
			var commands = Enumerable.Range(0, MatchRequestRules.MaxCommandsPerRequest + 1)
				.Select(_ => NoOp()).ToArray();
			Assert.That(MatchRequestRules.ValidateShape("request-1", commands), Is.EqualTo("too_many_commands"));
		}

		[Test]
		public void RejectsLongItemType()
		{
			var command = NoOp(new string('x', MatchRequestRules.MaxItemTypeLength + 1));
			Assert.That(MatchRequestRules.ValidateShape("request-1", [command]), Is.EqualTo("item_type_too_long"));
		}

		[Test]
		public void FingerprintIsStableAndIncludesExpectedTick()
		{
			var command = NoOp("x");
			var first = MatchRequestRules.Fingerprint([command], 10);
			var second = MatchRequestRules.Fingerprint([command], 10);
			var differentTick = MatchRequestRules.Fingerprint([command], 11);
			Assert.That(first, Is.EqualTo(second));
			Assert.That(first, Is.Not.EqualTo(differentTick));
		}

		[Test]
		public void FingerprintDoesNotCollideOnDelimiterLikePayloads()
		{
			var one = new[] { NoOp("x|False|0;NoOp|0|0|0|0|") };
			var two = new[] { NoOp("x"), NoOp() };
			Assert.That(MatchRequestRules.Fingerprint(one, 0), Is.Not.EqualTo(MatchRequestRules.Fingerprint(two, 0)));
		}

		[Test]
		public void FingerprintIncludesCommandCount()
		{
			Assert.That(
				MatchRequestRules.Fingerprint([NoOp()], 0),
				Is.Not.EqualTo(MatchRequestRules.Fingerprint([NoOp(), NoOp()], 0)));
		}
	}
}

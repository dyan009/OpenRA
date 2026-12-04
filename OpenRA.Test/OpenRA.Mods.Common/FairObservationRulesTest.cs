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

namespace OpenRA.Test
{
	[TestFixture]
	sealed class FairObservationRulesTest
	{
		[TestCase(true, true, true)]
		[TestCase(true, false, false)]
		[TestCase(false, true, false)]
		[TestCase(false, false, false)]
		public void ActorRequiresShroudAndNativeVisibility(bool shroud, bool native, bool expected)
		{
			Assert.That(FairObservationRules.CanObserve(shroud, native), Is.EqualTo(expected));
		}

		[Test]
		public void VisibleResourceUsesLiveDensity()
		{
			Assert.That(
				FairObservationRules.ResourceDensity(true, true, 7f, float.NaN),
				Is.EqualTo(7f));
		}

		[Test]
		public void FoggedResourceUsesRememberedDensity()
		{
			Assert.That(
				FairObservationRules.ResourceDensity(false, true, 9f, 3f),
				Is.EqualTo(3f));
		}

		[Test]
		public void NeverSeenResourceIsZero()
		{
			Assert.That(
				FairObservationRules.ResourceDensity(false, true, 9f, float.NaN),
				Is.EqualTo(0f));
			Assert.That(
				FairObservationRules.ResourceDensity(false, false, 9f, 3f),
				Is.EqualTo(0f));
		}
	}
}

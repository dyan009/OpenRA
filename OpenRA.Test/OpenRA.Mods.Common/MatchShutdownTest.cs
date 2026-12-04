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
using System.Threading;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MatchShutdownTest
	{
		[Test]
		public void StopUsesTimeoutEvenWhenTickLockIsHeld()
		{
			Log.AddChannel("rl-bridge", "");
			var type = typeof(MatchOutcomeRules).Assembly.GetType("OpenRA.Mods.Common.Traits.MatchState", true);
			var match = (object)RuntimeHelpers.GetUninitializedObject(type);
			var sync = new object();
			using var stopEvent = new ManualResetEventSlim(false);
			type.GetField("sync", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(match, sync);
			type.GetField("stopEvent", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(match, stopEvent);

			using var entered = new ManualResetEventSlim(false);
			var worker = new Thread(() =>
			{
				entered.Set();
				Thread.Sleep(2000);
			})
			{
				IsBackground = true
			};
			worker.Start();
			entered.Wait();
			type.GetField("clockThread", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(match, worker);

			var stop = type.GetMethod("Stop", BindingFlags.Public | BindingFlags.Instance);
			var result = true;
			Monitor.Enter(sync);
			try
			{
				result = (bool)stop.Invoke(match, new object[] { 200 });
			}
			finally
			{
				Monitor.Exit(sync);
			}

			worker.Join();
			Assert.That(result, Is.False);
		}

		[Test]
		public void StopCannotSucceedWhileSynchronousOperationIsActive()
		{
			Log.AddChannel("rl-bridge", "");
			var type = typeof(MatchOutcomeRules).Assembly.GetType("OpenRA.Mods.Common.Traits.MatchState", true);
			var match = (object)RuntimeHelpers.GetUninitializedObject(type);
			using var stopEvent = new ManualResetEventSlim(false);
			type.GetField("sync", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(match, new object());
			type.GetField("stopEvent", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(match, stopEvent);
			type.GetField("lifecycle", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(match, new object());

			var enter = type.GetMethod("TryEnterOperation", BindingFlags.Public | BindingFlags.Instance);
			var exit = type.GetMethod("ExitOperation", BindingFlags.Public | BindingFlags.Instance);
			var stop = type.GetMethod("Stop", BindingFlags.Public | BindingFlags.Instance);
			Assert.That((bool)enter.Invoke(match, null), Is.True);
			var result = (bool)stop.Invoke(match, new object[] { 100 });
			Assert.That(result, Is.False);
			exit.Invoke(match, null);
			result = (bool)stop.Invoke(match, new object[] { 100 });
			Assert.That(result, Is.True);
		}

		[Test]
		public void ClosingRejectsNewOperations()
		{
			Log.AddChannel("rl-bridge", "");
			var type = typeof(MatchOutcomeRules).Assembly.GetType("OpenRA.Mods.Common.Traits.MatchState", true);
			var match = (object)RuntimeHelpers.GetUninitializedObject(type);
			type.GetField("lifecycle", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(match, new object());

			var beginClose = type.GetMethod("BeginClose", BindingFlags.Public | BindingFlags.Instance);
			var enter = type.GetMethod("TryEnterOperation", BindingFlags.Public | BindingFlags.Instance);
			var enterRead = type.GetMethod("TryEnterReadOperation", BindingFlags.Public | BindingFlags.Instance);
			Assert.That((bool)beginClose.Invoke(match, null), Is.True);
			Assert.That((bool)enter.Invoke(match, null), Is.False);
			Assert.That((bool)enterRead.Invoke(match, null), Is.False);
			Assert.That((bool)beginClose.Invoke(match, null), Is.False);
		}

		[Test]
		public void AbortRejectsMutationsButAllowsTerminalReads()
		{
			Log.AddChannel("rl-bridge", "");
			var type = typeof(MatchOutcomeRules).Assembly.GetType("OpenRA.Mods.Common.Traits.MatchState", true);
			var match = (object)RuntimeHelpers.GetUninitializedObject(type);
			type.GetField("lifecycle", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(match, new object());
			type.GetField("aborting", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(match, true);

			var enter = type.GetMethod("TryEnterOperation", BindingFlags.Public | BindingFlags.Instance);
			var enterRead = type.GetMethod("TryEnterReadOperation", BindingFlags.Public | BindingFlags.Instance);
			var exit = type.GetMethod("ExitOperation", BindingFlags.Public | BindingFlags.Instance);
			Assert.That((bool)enter.Invoke(match, null), Is.False);
			Assert.That((bool)enterRead.Invoke(match, null), Is.True);
			exit.Invoke(match, null);
			Assert.That((bool)enterRead.Invoke(match, null), Is.True);
		}
	}
}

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
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Network;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class EchoConnectionReplayTest
	{
		static T Uninitialized<T>() where T : class =>
			(T)RuntimeHelpers.GetUninitializedObject(typeof(T));

		[Test]
		public void RecordedFrameMatchesDeliveredFrame()
		{
			var stream = new MemoryStream();
			var recorder = Uninitialized<ReplayRecorder>();
			var writerField = typeof(ReplayRecorder).GetField("writer", BindingFlags.NonPublic | BindingFlags.Instance);
			var bufferField = typeof(ReplayRecorder).GetField("preStartBuffer", BindingFlags.NonPublic | BindingFlags.Instance);
			writerField.SetValue(recorder, new BinaryWriter(stream));
			bufferField.SetValue(recorder, stream);

			var echo = new EchoConnection();
			echo.StartRecording(recorder);

			var orderManager = Uninitialized<OrderManager>();
			var pendingField = typeof(OrderManager).GetField("pendingOrders", BindingFlags.NonPublic | BindingFlags.Instance);
			var pending = new Dictionary<int, Queue<(int Frame, OrderPacket Orders)>>
			{
				[1] = new()
			};
			pendingField.SetValue(orderManager, pending);

			((IConnection)echo).Send(7, Array.Empty<Order>());
			((IConnection)echo).Receive(orderManager);

			var bytes = stream.ToArray();
			var recordedFrame = BitConverter.ToInt32(bytes, 8);
			var deliveredFrame = pending[1].Peek().Frame;
			Assert.That(recordedFrame, Is.EqualTo(deliveredFrame));
			Assert.That(recordedFrame, Is.EqualTo(8));
		}
	}
}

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
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Grpc.Core;
using RLProto = OpenRA.Mods.Common.RL;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// gRPC service implementation for the RL Bridge.
	/// Routes RPCs to the correct ExternalBotBridge session via session_id.
	/// In single-session (legacy) mode, session_id can be empty.
	/// </summary>
	public sealed class RLBridgeService : RLProto.RLBridge.RLBridgeBase
	{
		sealed class EngineIdentity
		{
			public readonly string Path;
			public readonly string Sha256;
			public readonly string Mvid;

			public EngineIdentity()
			{
				try
				{
					var assembly = typeof(RLBridgeService).Assembly;
					Path = assembly.Location ?? "";
					Mvid = assembly.ManifestModule.ModuleVersionId.ToString("N");
					Sha256 = HashFile(Path);
				}
				catch (Exception e)
				{
					Log.Write("rl-bridge", $"Could not capture engine assembly identity: {e.Message}");
					Path = "";
					Mvid = "";
					Sha256 = "";
				}
			}

			public string CurrentSha256 => HashFile(Path);
			public bool Stable => !string.IsNullOrEmpty(Sha256) && Sha256 == CurrentSha256;

			static string HashFile(string path)
			{
				try
				{
					using var stream = File.OpenRead(path);
					return Convert.ToHexString(SHA256.HashData(stream));
				}
				catch
				{
					return "";
				}
			}
		}

		static readonly EngineIdentity EngineIdentityInfo = new();
		static string EngineVersion => Game.ModData?.Manifest?.Metadata?.Version ?? "";

		/// <summary>
		/// Wait for a bridge to become available and activated.
		/// In multi-session mode with session_id, looks up immediately.
		/// In single-session mode, polls until the bridge activates (up to 60s).
		/// </summary>
		static async Task<ExternalBotBridge> WaitForBridge(string sessionId, CancellationToken ct)
		{
			// In multi-session mode with a specific session_id, look up directly
			if (!string.IsNullOrEmpty(sessionId))
			{
				// Session should already exist (created by CreateSession RPC)
				// CreateSession now blocks until ready, but keep a generous timeout
				for (var i = 0; i < 3000; i++)
				{
					var b = ExternalBotBridge.LookupSession(sessionId);
					if (b != null && b.IsEnabled)
						return b;

					await Task.Delay(100, ct);
				}

				return null;
			}

			// Legacy single-session mode: wait for any bridge to activate
			for (var i = 0; i < 600; i++)
			{
				var bridge = ExternalBotBridge.LookupSession("");
				if (bridge != null && bridge.IsEnabled)
					return bridge;

				await Task.Delay(100, ct);
			}

			return null;
		}

		/// <summary>
		/// Bidirectional streaming: game sends observations, agent sends actions.
		/// </summary>
		public override async Task GameSession(
			IAsyncStreamReader<RLProto.AgentAction> requestStream,
			IServerStreamWriter<RLProto.GameObservation> responseStream,
			ServerCallContext context)
		{
			// Streaming has no session_id, so it cannot address a specific
			// match bridge. Reject it while shared-World matches exist rather
			// than attaching to an arbitrary player and producing a split view.
			if (!RLSessionManager.Matches.IsEmpty)
				throw new RpcException(new Status(StatusCode.FailedPrecondition,
					"GameSession streaming is unavailable while real-time matches exist; use the match RPCs"));

			// For streaming, we don't have session_id upfront — use legacy lookup
			var bridge = await WaitForBridge("", context.CancellationToken);

			if (bridge == null)
			{
				Log.Write("rl-bridge", "GameSession rejected: bridge not activated within 60s timeout");
				return;
			}

			bridge.OnAgentConnected();
			Log.Write("rl-bridge", $"GameSession started for session {bridge.SessionId}");

			var ct = context.CancellationToken;

			try
			{
				// Observation sender: game → agent (runs independently)
				var obsTask = Task.Run(async () =>
				{
					try
					{
						while (!ct.IsCancellationRequested)
						{
							var obs = await bridge.ObservationReader.ReadAsync(ct);
							await responseStream.WriteAsync(obs, ct);
							if (obs.Done)
							{
								Log.Write("rl-bridge", $"Game over: {obs.Result}");
								break;
							}
						}
					}
					catch (OperationCanceledException) { }
					catch (ChannelClosedException) { }
				}, ct);

				// Action receiver: agent → game (runs independently)
				var actionTask = Task.Run(async () =>
				{
					try
					{
						while (await requestStream.MoveNext(ct))
							await bridge.ActionWriter.WriteAsync(requestStream.Current, ct);
					}
					catch (OperationCanceledException) { }
					catch (ChannelClosedException) { }
				}, ct);

				// Exit when either loop ends (game over, disconnect, or cancel)
				await Task.WhenAny(obsTask, actionTask);
			}
			finally
			{
				bridge.OnAgentDisconnected();
				Log.Write("rl-bridge", "GameSession ended");
			}
		}

		/// <summary>
		/// Unary RPC: advance N ticks with optional commands, return observation.
		/// Routes to the correct session via request.SessionId.
		/// </summary>
		public override async Task<RLProto.GameObservation> FastAdvance(
			RLProto.FastAdvanceRequest request,
			ServerCallContext context)
		{
			if (RLSessionManager.Matches.ContainsKey(request.SessionId))
				throw new RpcException(new Status(StatusCode.FailedPrecondition,
					"This session is a real-time match; use SubmitMatchActions/GetMatchObservation"));

			try
			{
				var bridge = await WaitForBridge(request.SessionId, context.CancellationToken);

				if (bridge == null)
					throw new RpcException(new Status(StatusCode.Unavailable,
						$"Bridge not activated within 300s (session_id={request.SessionId})"));

				return await bridge.RequestFastAdvance(
					request.Ticks, request.Commands, context.CancellationToken,
					request.CheckEventsEvery,
					request.EnabledInterrupts.Count > 0 ? request.EnabledInterrupts : null);
			}
			catch (RpcException)
			{
				throw;
			}
			catch (Exception e)
			{
				Log.Write("rl-bridge", $"FastAdvance error for session {request.SessionId}: {e}");
				throw;
			}
		}

		/// <summary>
		/// Unary RPC: query current game state on demand.
		/// </summary>
		public override Task<RLProto.GameState> GetState(
			RLProto.StateRequest request,
			ServerCallContext context)
		{
			if (RLSessionManager.Matches.TryGetValue(request.SessionId, out var match))
			{
				if (!match.TryEnterReadOperation())
					throw new RpcException(new Status(StatusCode.FailedPrecondition,
						$"Match {request.SessionId} is closing"));
				try { return Task.FromResult(match.GetLegacyState()); }
				finally { match.ExitOperation(); }
			}

			var bridge = ExternalBotBridge.LookupSession(request.SessionId);
			if (bridge == null)
			{
				return Task.FromResult(new RLProto.GameState
				{
					Phase = "no_bridge"
				});
			}

			return Task.FromResult(bridge.GetCurrentState());
		}

		/// <summary>
		/// Create a new game session. Only available in multi-session mode.
		/// </summary>
		public override async Task<RLProto.CreateSessionResponse> CreateSession(
			RLProto.CreateSessionRequest request,
			ServerCallContext context)
		{
			if (!ExternalBotBridge.MultiSessionMode)
				throw new RpcException(new Status(StatusCode.Unimplemented,
					"CreateSession is only available in multi-session mode"));

			var sessionId = RLSessionManager.CreateSession(
				request.MapName, request.Bots, request.Seed, request.Match);

			if (request.Match != null)
			{
				string error = null;
				RLProto.MatchStateResponse state;
				try
				{
					state = await Task.Run(
						() => RLSessionManager.WaitForMatch(sessionId, context.CancellationToken, out error),
						context.CancellationToken);
				}
				catch (OperationCanceledException)
				{
					RLSessionManager.DestroySession(sessionId);
					throw new RpcException(new Status(StatusCode.Cancelled,
						$"Real-time match {sessionId} creation cancelled"));
				}

				if (state == null)
				{
					RLSessionManager.DestroySession(sessionId);
					throw new RpcException(new Status(StatusCode.Unavailable,
						$"Match {sessionId} did not become ready: {error}"));
				}

				var response = new RLProto.CreateSessionResponse
				{
					SessionId = sessionId,
					Seed = state.Seed,
					MapName = request.MapName,
					EngineVersion = EngineVersion,
					EngineAssemblySha256 = EngineIdentityInfo.Sha256,
					EngineMvid = EngineIdentityInfo.Mvid,
					EngineAssemblyPath = EngineIdentityInfo.Path,
					EngineAssemblyStable = EngineIdentityInfo.Stable,
					EngineAssemblySha256Current = EngineIdentityInfo.CurrentSha256,
					MapSha256 = state.MapSha256,
					MapSource = state.MapSource,
				};
				response.Players.AddRange(state.Players);
				return response;
			}

			return new RLProto.CreateSessionResponse
			{
				SessionId = sessionId,
				EngineVersion = EngineVersion,
				EngineAssemblySha256 = EngineIdentityInfo.Sha256,
				EngineMvid = EngineIdentityInfo.Mvid,
				EngineAssemblyPath = EngineIdentityInfo.Path,
				EngineAssemblyStable = EngineIdentityInfo.Stable,
				EngineAssemblySha256Current = EngineIdentityInfo.CurrentSha256,
			};
		}

		static MatchState EnterMatchOperation(string sessionId)
		{
			if (!RLSessionManager.Matches.TryGetValue(sessionId, out var match))
				throw new RpcException(new Status(StatusCode.NotFound,
					$"Match {sessionId} not found"));

			if (!match.TryEnterOperation())
				throw new RpcException(new Status(StatusCode.FailedPrecondition,
					$"Match {sessionId} is closing or aborting"));

			return match;
		}

		static MatchState EnterMatchReadOperation(string sessionId)
		{
			if (!RLSessionManager.Matches.TryGetValue(sessionId, out var match))
				throw new RpcException(new Status(StatusCode.NotFound,
					$"Match {sessionId} not found"));

			if (!match.TryEnterReadOperation())
				throw new RpcException(new Status(StatusCode.FailedPrecondition,
					$"Match {sessionId} is closing"));

			return match;
		}

		/// <summary>
		/// Submit actions for one player. Returns once the batch is validated
		/// and queued; the match clock applies it at the next tick boundary.
		/// </summary>
		public override Task<RLProto.SubmitMatchActionsResponse> SubmitMatchActions(
			RLProto.SubmitMatchActionsRequest request,
			ServerCallContext context)
		{
			var match = EnterMatchOperation(request.SessionId);
			try
			{
				return Task.FromResult(match.Submit(request));
			}
			finally
			{
				match.ExitOperation();
			}
		}

		/// <summary>
		/// Long-poll for the next observation snapshot for a player.
		/// </summary>
		public override async Task<RLProto.MatchObservationResponse> GetMatchObservation(
			RLProto.MatchObservationRequest request,
			ServerCallContext context)
		{
			var match = EnterMatchReadOperation(request.SessionId);
			try
			{
				var timeoutMs = request.TimeoutMs <= 0 ? 30000 : Math.Min(request.TimeoutMs, 120000);
				var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

				while (true)
				{
					context.CancellationToken.ThrowIfCancellationRequested();
					if (match.IsClosing)
						throw new RpcException(new Status(StatusCode.Aborted,
							$"Match {request.SessionId} is closing"));
					// An in-flight abort must not wait for a long-poll that is
					// itself waiting for a terminal observation. Once terminal
					// publication completes, read-only calls can fetch it.
					if (match.IsAborting && !match.IsDone)
						throw new RpcException(new Status(StatusCode.Aborted,
							$"Match {request.SessionId} is aborting"));

					if (match.TryGetObservation(request.PlayerId, request.KnownTick, out _, out var ready))
						return ready;

					if (match.IsDone)
					{
						var final = match.BuildObservationResponse(request.PlayerId);
						if (final != null)
							return final;
					}

					if (DateTime.UtcNow >= deadline)
					{
						var current = match.BuildObservationResponse(request.PlayerId);
						if (current != null)
							return current;

						throw new RpcException(new Status(StatusCode.NotFound,
							$"Player {request.PlayerId} not found in match {request.SessionId}"));
					}

					await Task.Delay(20, context.CancellationToken);
				}
			}
			finally
			{
				match.ExitOperation();
			}
		}

		public override Task<RLProto.MatchStateResponse> GetMatchState(
			RLProto.MatchStateRequest request,
			ServerCallContext context)
		{
			var match = EnterMatchReadOperation(request.SessionId);
			try
			{
				return Task.FromResult(match.GetState());
			}
			finally
			{
				match.ExitOperation();
			}
		}

		public override Task<RLProto.GetMatchReceiptsResponse> GetMatchReceipts(
			RLProto.GetMatchReceiptsRequest request,
			ServerCallContext context)
		{
			var match = EnterMatchReadOperation(request.SessionId);
			try
			{
				return Task.FromResult(match.GetReceipts(request.PlayerId, request.AfterSequence));
			}
			finally
			{
				match.ExitOperation();
			}
		}

		public override Task<RLProto.StateCheckpointResponse> GetStateCheckpoint(
			RLProto.StateCheckpointRequest request,
			ServerCallContext context)
		{
			var match = EnterMatchReadOperation(request.SessionId);
			try
			{
				return Task.FromResult(match.GetStateCheckpoint());
			}
			finally
			{
				match.ExitOperation();
			}
		}

		public override Task<RLProto.AbortMatchResponse> AbortMatch(
			RLProto.AbortMatchRequest request,
			ServerCallContext context)
		{
			if (!RLSessionManager.Matches.TryGetValue(request.SessionId, out var match))
				throw new RpcException(new Status(StatusCode.NotFound,
					$"Match {request.SessionId} not found"));

			var stopped = match.Abort(string.IsNullOrEmpty(request.Reason) ? "aborted" : request.Reason);
			return Task.FromResult(new RLProto.AbortMatchResponse
			{
				Accepted = true,
				Requested = true,
				Stopped = stopped,
			});
		}

		public override Task<RLProto.AdvanceMatchResponse> AdvanceMatch(
			RLProto.AdvanceMatchRequest request,
			ServerCallContext context)
		{
			context.CancellationToken.ThrowIfCancellationRequested();
			var match = EnterMatchOperation(request.SessionId);
			try
			{
				// Once execution starts it is one owned step: the engine
				// completes and caches the outcome, so a caller retry with the
				// same ID can never execute it twice.
				context.CancellationToken.ThrowIfCancellationRequested();
				return Task.FromResult(match.AdvanceSynchronous(request));
			}
			finally
			{
				match.ExitOperation();
			}
		}

		/// <summary>
		/// Destroy a game session. Only available in multi-session mode.
		/// </summary>
		public override Task<RLProto.DestroySessionResponse> DestroySession(
			RLProto.DestroySessionRequest request,
			ServerCallContext context)
		{
			if (!ExternalBotBridge.MultiSessionMode)
				throw new RpcException(new Status(StatusCode.Unimplemented,
					"DestroySession is only available in multi-session mode"));

			// Destroy is best-effort — never fail the RPC
			try { RLSessionManager.DestroySession(request.SessionId); }
			catch (Exception e) { Log.Write("rl-bridge", $"DestroySession error: {e}"); }

			return Task.FromResult(new RLProto.DestroySessionResponse());
		}
	}
}

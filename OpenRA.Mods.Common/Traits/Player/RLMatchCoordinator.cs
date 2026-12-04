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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using OpenRA.Network;
using OpenRA.Support;
using OpenRA.Traits;
using RLProto = OpenRA.Mods.Common.RL;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// Pure roster validation for a two-player real-time match.
	/// </summary>
	public static class MatchRoster
	{
		public static string[] Select(IReadOnlyList<string> actual, IReadOnlyList<string> requested)
		{
			if (actual.Count != 2 || actual.Distinct(StringComparer.Ordinal).Count() != 2)
				throw new InvalidOperationException(
					$"A real-time match requires exactly 2 distinct external players, found {actual.Count}");

			if (requested.Count == 0)
				return actual.OrderBy(n => n, StringComparer.Ordinal).ToArray();

			if (requested.Count != 2 || requested.Distinct(StringComparer.Ordinal).Count() != 2)
				throw new InvalidOperationException("player_ids must contain exactly two distinct player names");

			var wanted = new HashSet<string>(requested, StringComparer.Ordinal);
			var available = new HashSet<string>(actual, StringComparer.Ordinal);
			if (!wanted.SetEquals(available))
				throw new InvalidOperationException(
					$"player_ids [{string.Join(",", wanted)}] do not match external players [{string.Join(",", actual)}]");

			return actual.Where(wanted.Contains).OrderBy(n => n, StringComparer.Ordinal).ToArray();
		}
	}

	public readonly record struct MatchOutcome(
		bool Done, bool Truncated, string Winner, string Reason);

	/// <summary>
	/// Pure competitive outcome rules (victory, elimination, draw, tick limit).
	/// </summary>
	public static class MatchOutcomeRules
	{
		public static MatchOutcome Resolve(
			IReadOnlyList<(string Id, WinState State)> players, int tick, int maxTicks)
		{
			if (players.Count == 0)
				return new MatchOutcome(false, false, "", "");

			if (players.All(p => p.State != WinState.Undefined))
			{
				var won = players.FirstOrDefault(p => p.State == WinState.Won);
				var hasWinner = !string.IsNullOrEmpty(won.Id);
				return new MatchOutcome(
					true, false, hasWinner ? won.Id : "", hasWinner ? "victory" : "draw");
			}

			if (players.Count == 2)
			{
				var lost = players.Count(p => p.State == WinState.Lost);
				var alive = players.Where(p => p.State == WinState.Undefined).ToArray();
				if (lost > 0 && alive.Length <= 1)
					return new MatchOutcome(
						true, false,
						alive.Length == 1 ? alive[0].Id : "",
						alive.Length == 1 ? "elimination" : "draw");
			}

			if (maxTicks > 0 && tick >= maxTicks)
				return new MatchOutcome(true, true, "", "tick_limit");

			return new MatchOutcome(false, false, "", "");
		}
	}

	/// <summary>
	/// Bounded request-shape checks and unambiguous retry identity.
	/// </summary>
	public static class MatchRequestRules
	{
		public const int MaxCommandsPerRequest = 32;
		public const int MaxRequestIdLength = 128;
		public const int MaxItemTypeLength = 64;
		public const int MaxRequestBytes = 16 * 1024;

		public static string ValidateShape(string requestId, IEnumerable<RLProto.Command> commands)
		{
			if (string.IsNullOrEmpty(requestId))
				return "missing_request_id";
			if (requestId.Length > MaxRequestIdLength)
				return "request_id_too_long";

			var bytes = 0;
			var count = 0;
			foreach (var command in commands)
			{
				count++;
				if (count > MaxCommandsPerRequest)
					return "too_many_commands";

				var item = command.ItemType ?? "";
				if (item.Length > MaxItemTypeLength)
					return "item_type_too_long";

				// Conservative fixed overhead plus the only variable-length field.
				bytes += 32 + Encoding.UTF8.GetByteCount(item);
				if (bytes > MaxRequestBytes)
					return "request_too_large";
			}

			return "";
		}

		public static string Fingerprint(IEnumerable<RLProto.Command> commands, int expectedTick)
		{
			using var buffer = new MemoryStream();
			using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
			{
				var list = commands.ToList();
				writer.Write(expectedTick);
				writer.Write(list.Count);
				foreach (var command in list)
				{
					writer.Write((int)command.Action);
					writer.Write(command.ActorId);
					writer.Write(command.TargetActorId);
					writer.Write(command.TargetX);
					writer.Write(command.TargetY);
					var item = command.ItemType ?? "";
					writer.Write(item.Length);
					writer.Write(Encoding.UTF8.GetBytes(item));
					writer.Write(command.Queued);
					writer.Write(command.Ticks);
				}
			}

			return Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
		}
	}

	/// <summary>
	/// One externally controlled player inside a real-time match.
	/// </summary>
	internal sealed class MatchPlayer
	{
		public readonly ExternalBotBridge Bridge;
		public readonly Player Player;
		public readonly string PlayerId;
		public readonly ActionHandler Handler;
		public readonly ObservationSerializer Serializer;
		public readonly Queue<PendingCommandBatch> Pending = new();
		public readonly Dictionary<string, int> BuildCooldownUntil = new(StringComparer.OrdinalIgnoreCase);
		public readonly Dictionary<string, RLProto.SubmitMatchActionsResponse> RequestCache = new(StringComparer.Ordinal);
		public readonly Dictionary<string, string> RequestFingerprints = new(StringComparer.Ordinal);
		public readonly Queue<RLProto.ActionReceipt> Receipts = new();

		public RLProto.GameObservation Observation;
		public int ObservationTick = -1;
		public int LastSubmittedTick = -1;
		public int LastAppliedTick = -1;

		// Application-level request-rate guard. Refilled by the match clock.
		public double RateTokens = 75;
		public double LastRateMs;

		public long NextReceiptSequence = 1;

		public MatchPlayer(ExternalBotBridge bridge)
		{
			Bridge = bridge;
			Player = bridge.Player;
			PlayerId = Player.InternalName;
			Handler = bridge.CommandHandler;
			Serializer = bridge.Serializer;
		}

		public RLProto.MatchPlayerInfo Info(World world, string viewerId, bool revealSpawns)
		{
			var client = world.LobbyInfo.ClientWithIndex(Player.ClientIndex);
			var reveal = revealSpawns || string.Equals(viewerId, PlayerId, StringComparison.Ordinal);
			return new RLProto.MatchPlayerInfo
			{
				PlayerId = PlayerId,
				Slot = client?.Slot ?? PlayerId,
				Faction = Player.Faction?.InternalName ?? "",
				Team = client?.Team ?? 0,
				SpawnPoint = reveal ? Player.SpawnPoint : 0,
				SpawnX = reveal ? Player.HomeLocation.X : 0,
				SpawnY = reveal ? Player.HomeLocation.Y : 0,
			};
		}
	}

	internal sealed class PendingCommandBatch
	{
		public string RequestId;
		public List<RLProto.Command> Commands;
		public List<int> OriginalIndexes;
		public int SubmittedTick;
		public int ExpectedTick;
		public DateTime ReceivedUtc;
	}

	/// <summary>
	/// Owns the single server-side clock for a real-time multi-agent match.
	/// Agents submit actions asynchronously; the clock applies them at tick
	/// boundaries and publishes one observation snapshot per player.
	/// </summary>
	internal sealed class MatchState
	{
		public const int MaxCommandsPerRequest = 32;
		public const int MaxPendingBatches = 32;
		public const int MaxCachedRequests = 20000;
		public const int MaxReceipts = 20000;
		public const int MaxSyncStepBytes = 16 * 1024 * 1024;
		public const int MaxSyncStepTombstones = 200000;
		const int MaxBatchesPerTickPerPlayer = 2;
		const int MaxCommandsPerTickPerPlayer = 64;
		const double RequestBurst = 75;
		const double RequestRatePerSecond = 25;

		public readonly string SessionId;
		public readonly World World;
		public readonly OrderManager OrderManager;
		public readonly ReplayRecorder ReplayRecorder;
		public readonly MatchPlayer[] Players;
		public readonly int TicksPerSecond;
		public readonly int ObservationInterval;
		public readonly int MaxTicks;
		public readonly bool FairObservation;
		public readonly bool RevealSpawns;
		public readonly bool RealTime;
		public readonly int Seed;
		public readonly string MapName;
		public readonly string MapSource;
		public readonly string MapSha256;
		public readonly DateTime StartedUtc = DateTime.UtcNow;

		readonly object sync = new();
		readonly ManualResetEventSlim stopEvent = new(false);
		readonly Stopwatch clock = Stopwatch.StartNew();

		Thread clockThread;
		volatile bool stopping;
		volatile string abortReason;
		bool done;
		bool truncated;
		bool technical;
		string failureReason = "";
		string winner = "";
		string endReason = "";
		int lastPublishedTick = -1;
		bool pendingReceiptsFinalized;
		double nextTickMs;
		readonly object lifecycle = new();
		int activeOperations;
		bool closing;
		volatile bool aborting;
		readonly Dictionary<string, (string Fingerprint, RLProto.AdvanceMatchResponse Response)> SyncStepCache = new(StringComparer.Ordinal);
		readonly LinkedList<string> SyncStepOrder = new();
		readonly Dictionary<string, string> SyncStepTombstones = new(StringComparer.Ordinal);
		long SyncStepCacheBytes;

		public MatchState(
			string sessionId,
			World world,
			OrderManager orderManager,
			ReplayRecorder replayRecorder,
			IEnumerable<ExternalBotBridge> bridges,
			RLProto.MatchConfig config,
			int seed,
			string mapName,
			string mapSource,
			string mapSha256)
		{
			SessionId = sessionId;
			World = world;
			OrderManager = orderManager;
			ReplayRecorder = replayRecorder;
			Seed = seed;
			MapName = mapName;
			MapSource = mapSource ?? "";
			MapSha256 = mapSha256 ?? "";

			TicksPerSecond = Math.Max(1, Math.Min(config.TicksPerSecond <= 0 ? 25 : config.TicksPerSecond, 200));
			ObservationInterval = Math.Max(1, config.ObservationInterval <= 0 ? 5 : config.ObservationInterval);
			MaxTicks = Math.Max(0, config.MaxTicks);
			FairObservation = config.FairObservation;
			RevealSpawns = config.RevealSpawns;
			RealTime = config.RealTime;

			var enabled = bridges
				.Where(b => b != null && b.IsEnabled && b.Player != null)
				.OrderBy(b => b.Player.InternalName, StringComparer.Ordinal)
				.ToList();

			var selectedNames = MatchRoster.Select(
				enabled.Select(b => b.Player.InternalName).ToArray(),
				config.PlayerIds);

			Players = selectedNames
				.Select(name => enabled.First(b => string.Equals(b.Player.InternalName, name, StringComparison.Ordinal)))
				.Select(b => new MatchPlayer(b))
				.ToArray();
		}

		public int Tick
		{
			get { lock (sync) return World.WorldTick; }
		}

		public bool IsDone
		{
			get { lock (sync) return done; }
		}

		public bool IsReady
		{
			get
			{
				lock (sync)
					return Players.Length == 2 && Players.All(p => p.Observation != null) && !done && !technical;
			}
		}

		public bool Start()
		{
			foreach (var p in Players)
			{
				p.Bridge.ManagedByMatch = true;
				p.Bridge.MatchPlayerId = p.PlayerId;
			}

			// Activation paused the world. The match clock is the only owner
			// of the unpause decision, so both players start at tick 0.
			World.SetLocalPauseState(false);

			// Publish an initial snapshot before the clock starts so both
			// agents can make their opening decision from tick 0.
			lock (sync)
			{
				if (!PublishLocked())
				{
					MarkTechnicalLocked("initial_observation_failed");
					return false;
				}
			}

			if (!RealTime)
			{
				Log.Write("rl-bridge", $"Synchronous match {SessionId} ready: {Players.Length} players, observation every {ObservationInterval} ticks, max {MaxTicks} ticks, seed {Seed}");
				return true;
			}

			clockThread = new Thread(Run)
			{
				IsBackground = true,
				Name = $"RL-Match-{SessionId}"
			};
			clockThread.Start();

			Log.Write("rl-bridge", $"Match {SessionId} started: {Players.Length} players, {TicksPerSecond} tps, observation every {ObservationInterval} ticks, max {MaxTicks} ticks, seed {Seed}");
			return true;
		}

		void Run()
		{
			var period = 1000.0 / TicksPerSecond;
			nextTickMs = 0;

			while (true)
			{
				lock (sync)
				{
					if (done)
						break;

					if (!string.IsNullOrEmpty(abortReason))
					{
						MarkTechnicalLocked(abortReason);
						PublishLocked();
						try { World.EndGame(); }
						catch { /* world teardown is best effort */ }
						break;
					}

					if (stopping)
						break;
				}

				var wait = nextTickMs - clock.Elapsed.TotalMilliseconds;
				if (wait > 0.5)
				{
					if (stopEvent.Wait((int)Math.Min(wait, 50)))
						break;
					continue;
				}

				// Never burst more than one tick to catch up; real-time
				// backpressure is more important than wall-clock accuracy.
				nextTickMs = Math.Max(nextTickMs + period, clock.Elapsed.TotalMilliseconds);

				lock (sync)
				{
					if (stopping || done)
						break;

					try
					{
						if (World.IsGameOver)
						{
							FinishCompetitiveLocked("world_game_over");
							PublishLocked();
							World.EndGame();
							break;
						}

						ApplyPendingActionsLocked();
						TickOnceLocked();
						CheckEndLocked();

						if (done || lastPublishedTick < 0 ||
							World.WorldTick - lastPublishedTick >= ObservationInterval)
						{
							if (!PublishLocked())
							{
								World.EndGame();
								break;
							}
						}

						if (done)
						{
							// Finalize replay metadata and stop the world after
							// the terminal snapshot has been built.
							World.EndGame();
							break;
						}
					}
					catch (Exception e)
					{
						Log.Write("rl-bridge", $"Match {SessionId} clock error at tick {World.WorldTick}: {e}");
						MarkTechnicalLocked("error");
						PublishLocked();
						try { World.EndGame(); }
						catch { /* world teardown is best effort */ }
						break;
					}
				}
			}

			stopEvent.Set();
			Log.Write("rl-bridge", $"Match {SessionId} clock stopped at tick {World.WorldTick}, done={done}, technical={technical}, winner='{winner}', reason='{endReason}'");
		}

		void TickOnceLocked()
		{
			OrderManager.LastTickTime.Value = 0;

			Sync.RunUnsynced(false, World, () =>
			{
				OrderManager.TickImmediate();
				return true;
			});

			if (OrderManager.TryTick())
				World.Tick();
		}

		void ApplyPendingActionsLocked()
		{
			// Alternate the first player each tick so one busy queue cannot
			// always consume the other player's simulated time.
			var start = World.WorldTick % 2 == 0 ? 0 : 1;
			for (var offset = 0; offset < Players.Length; offset++)
			{
				var player = Players[(start + offset) % Players.Length];
				var batches = 0;
				var commandBudget = MaxCommandsPerTickPerPlayer;

				while (player.Pending.Count > 0 && batches < MaxBatchesPerTickPerPlayer && commandBudget > 0)
				{
					var batch = player.Pending.Dequeue();
					batches++;
					commandBudget -= batch.Commands.Count;

					List<RLProto.CommandResult> results;
					var status = "applied";
					try
					{
						results = player.Handler.IssueCommands(batch.Commands, batch.OriginalIndexes);
						if (results.Any(r => !r.Accepted))
							status = "applied_with_rejections";
					}
					catch (Exception e)
					{
						Log.Write("rl-bridge", $"Match {SessionId} action application error for {batch.RequestId}: {e}");
						results = batch.Commands.Select((c, i) => new RLProto.CommandResult
						{
							Index = batch.OriginalIndexes[i],
							Accepted = false,
							Reason = "application_error",
						}).ToList();
						status = "error";
					}

					player.LastAppliedTick = World.WorldTick;
					RecordReceiptLocked(player, batch, results, status);
					var rejected = results.Count(r => !r.Accepted);
					Log.Write("rl-bridge", $"Match {SessionId} applied {batch.RequestId} for {player.PlayerId} at tick {World.WorldTick}: {results.Count - rejected} accepted, {rejected} rejected ({status})");
				}
			}
		}

		void RecordReceiptLocked(MatchPlayer player, PendingCommandBatch batch, List<RLProto.CommandResult> results, string status)
		{
			var receipt = new RLProto.ActionReceipt
			{
				RequestId = batch.RequestId,
				Sequence = player.NextReceiptSequence++,
				QueuedTick = batch.SubmittedTick,
				AppliedTick = World.WorldTick,
				Status = status,
			};
			receipt.Results.AddRange(results);
			player.Receipts.Enqueue(receipt);
			while (player.Receipts.Count > MaxReceipts)
				player.Receipts.Dequeue();
		}

		void CheckEndLocked()
		{
			var outcome = MatchOutcomeRules.Resolve(
				Players.Select(p => (p.PlayerId, p.Player.WinState)).ToArray(),
				World.WorldTick,
				MaxTicks);

			if (!outcome.Done)
				return;

			done = true;
			truncated = outcome.Truncated;
			technical = false;
			winner = outcome.Winner;
			endReason = outcome.Reason;
		}

		void FinishCompetitiveLocked(string reason)
		{
			done = true;
			truncated = false;
			technical = false;
			endReason = reason;
			winner = Players
				.Select(p => p.Player)
				.FirstOrDefault(p => p.WinState == WinState.Won)?.InternalName ?? "";

			if (Players.All(p => p.Player.WinState == WinState.Undefined))
				winner = "";
		}

		void MarkTechnicalLocked(string reason)
		{
			done = true;
			truncated = true;
			technical = true;
			winner = "";
			endReason = reason;
			failureReason = reason;
		}

		void FinalizePendingReceiptsLocked()
		{
			if (!done || pendingReceiptsFinalized)
				return;

			// Any batch still queued when the match ends will never execute.
			// Record an explicit cancelled receipt so the runner can reconcile
			// accepted submissions with terminal evidence.
			pendingReceiptsFinalized = true;
			foreach (var player in Players)
			{
				while (player.Pending.Count > 0)
				{
					var pending = player.Pending.Dequeue();
					var cancelled = pending.Commands.Select((c, i) => new RLProto.CommandResult
					{
						Index = pending.OriginalIndexes[i],
						Accepted = false,
						Reason = "match_ended",
					}).ToList();
					RecordReceiptLocked(player, pending, cancelled, "cancelled");
				}
			}
		}

		void PublishUnavailableLocked(string reason)
		{
			if (done)
				FinalizePendingReceiptsLocked();

			var tick = World.WorldTick;
			foreach (var player in Players)
			{
				player.Observation = new RLProto.GameObservation
				{
					Tick = tick,
					Done = true,
					Result = "",
					EpisodeId = SessionId ?? "",
					Unavailable = true,
					UnavailableReason = reason,
				};
				player.ObservationTick = tick;
			}

			lastPublishedTick = tick;
		}

		bool PublishLocked()
		{
			FinalizePendingReceiptsLocked();

			// Build every player's payload before mutating any published state.
			// A partial publication would combine one player's terminal result
			// with another player's older payload after a technical failure.
			var tick = World.WorldTick;
			var staged = new List<(MatchPlayer Player, RLProto.GameObservation Observation)>();
			foreach (var player in Players)
			{
				var published = false;
				for (var attempt = 0; attempt < 2 && !published; attempt++)
				{
					try
					{
						var obs = player.Bridge.BuildObservation(FairObservation);
						obs.Tick = tick;
						obs.Done = done;
						obs.Result = ResultFor(player);
						obs.Unavailable = false;
						obs.UnavailableReason = "";
						staged.Add((player, obs));
						published = true;
					}
					catch (Exception e)
					{
						Log.Write("rl-bridge", $"Match {SessionId} observation failed for {player.PlayerId} (attempt {attempt + 1}): {e}");
					}
				}

				if (!published)
				{
					// Do not leave a stale payload beside a newer terminal wrapper.
					// Publish an explicit empty terminal snapshot for both players.
					MarkTechnicalLocked("observation_failed");
					foreach (var failed in Players)
					{
						failed.Observation = new RLProto.GameObservation
						{
							Tick = tick,
							Done = true,
							Result = "",
							EpisodeId = SessionId ?? "",
							Unavailable = true,
							UnavailableReason = "observation_failed",
						};
						failed.ObservationTick = tick;
					}

					lastPublishedTick = tick;
					return false;
				}
			}

			foreach (var (player, observation) in staged)
			{
				player.Observation = observation;
				player.ObservationTick = tick;
			}

			lastPublishedTick = tick;
			return true;
		}

		string ResultFor(MatchPlayer player)
		{
			if (!done || truncated || technical)
				return "";

			if (string.IsNullOrEmpty(winner))
				return "draw";

			return string.Equals(player.PlayerId, winner, StringComparison.Ordinal) ? "win" : "lose";
		}

		public RLProto.MatchStateResponse GetState()
		{
			lock (sync)
			{
				var response = new RLProto.MatchStateResponse
				{
					SessionId = SessionId,
					Tick = World.WorldTick,
					Done = done,
					Winner = winner,
					EndReason = endReason,
					Truncated = truncated,
					MaxTicks = MaxTicks,
					RealTime = RealTime,
					TechnicalFailure = technical,
					FailureReason = failureReason,
					Seed = Seed,
					MapSha256 = MapSha256,
					MapSource = MapSource,
				};

				response.Players.AddRange(Players.Select(p => p.Info(World, "", RevealSpawns)));
				return response;
			}
		}

		public RLProto.StateCheckpointResponse GetStateCheckpoint()
		{
			lock (sync)
			{
				var hash = RLStateCheckpoint.ComputeSha256(World, out var error);
				return new RLProto.StateCheckpointResponse
				{
					Tick = World.WorldTick,
					Sha256 = hash,
					CanonicalVersion = RLStateCheckpoint.CanonicalVersion,
					Error = error,
				};
			}
		}

		public RLProto.GameState GetLegacyState()
		{
			lock (sync)
			{
				var player = Players.FirstOrDefault();
				var enemy = Players.Skip(1).FirstOrDefault();
				return new RLProto.GameState
				{
					EpisodeId = SessionId,
					Tick = World.WorldTick,
					Phase = technical ? "error" : done ? "game_over" : "playing",
					Winner = winner,
					PlayerCount = Players.Length,
					PlayerFaction = player?.Player.Faction?.InternalName ?? "",
					EnemyFaction = enemy?.Player.Faction?.InternalName ?? "",
				};
			}
		}

		public bool TryGetObservation(string playerId, int knownTick, out MatchPlayer player, out RLProto.MatchObservationResponse response)
		{
			lock (sync)
			{
				player = Players.FirstOrDefault(p => string.Equals(p.PlayerId, playerId, StringComparison.Ordinal));
				if (player == null || player.Observation == null)
				{
					response = null;
					return false;
				}

				// Terminal snapshots are idempotent: a client may need to fetch
				// the final observation even if it already knows the tick.
				// Synchronous steps have no clock to wait for, so return the
				// current snapshot when the caller is already at that tick.
				if (!done && player.ObservationTick <= knownTick && RealTime)
				{
					response = null;
					return false;
				}

				response = BuildObservationResponseLocked(player);
				return true;
			}
		}

		public RLProto.MatchObservationResponse BuildObservationResponse(string playerId)
		{
			lock (sync)
			{
				var player = Players.FirstOrDefault(p => string.Equals(p.PlayerId, playerId, StringComparison.Ordinal));
				if (player == null)
					return null;

				return BuildObservationResponseLocked(player);
			}
		}

		RLProto.MatchObservationResponse BuildObservationResponseLocked(MatchPlayer player)
		{
			var response = new RLProto.MatchObservationResponse
			{
				SessionId = SessionId,
				PlayerId = player.PlayerId,
				Tick = player.ObservationTick,
				Observation = player.Observation,
				Done = done,
				Winner = winner,
				Result = ResultFor(player),
				EndReason = endReason,
				Truncated = truncated,
				TechnicalFailure = technical,
				FailureReason = failureReason,
				ObservationUnavailable = player.Observation?.Unavailable ?? true,
				ObservationError = player.Observation?.UnavailableReason ?? "",
			};

			response.Players.AddRange(Players.Select(p => p.Info(World, player.PlayerId, RevealSpawns)));
			return response;
		}

		public RLProto.SubmitMatchActionsResponse Submit(RLProto.SubmitMatchActionsRequest request)
		{
			// Immutable shape checks never need the simulation lock. Keep
			// malformed/flood traffic from blocking the clock and opponent.
			var preLockShapeError = MatchRequestRules.ValidateShape(request.RequestId, request.Commands);
			if (!string.IsNullOrEmpty(preLockShapeError))
				return new RLProto.SubmitMatchActionsResponse
				{
					Accepted = false,
					Reason = preLockShapeError,
					Tick = 0,
					SubmittedTick = 0,
				};

			lock (sync)
			{
				var player = Players.FirstOrDefault(p => string.Equals(p.PlayerId, request.PlayerId, StringComparison.Ordinal));
				if (player == null)
				{
					return new RLProto.SubmitMatchActionsResponse
					{
						Accepted = false,
						Reason = "unknown_player",
						Tick = World.WorldTick,
						SubmittedTick = World.WorldTick,
					};
				}

				if (player.RequestCache.Count >= MaxCachedRequests &&
					!player.RequestCache.ContainsKey(request.RequestId))
					return Reject("request_cache_full");

				// Every request, including a cached retry, consumes ingress
				// budget. Synchronous steps are already paced by the shared
				// barrier, so they do not use the wall-clock token bucket.
				if (RealTime && !TakeRequestToken(player))
					return Reject("rate_limited");

				var fingerprint = MatchRequestRules.Fingerprint(request.Commands, request.ExpectedTick);
				if (player.RequestCache.TryGetValue(request.RequestId, out var cached))
				{
					if (!player.RequestFingerprints.TryGetValue(request.RequestId, out var previous) ||
						!string.Equals(previous, fingerprint, StringComparison.Ordinal))
						return Reject("request_id_conflict");

					return cached.Clone();
				}

				if (done)
				{
					var finished = Reject("match_done");
					CacheResult(player, request.RequestId, finished, fingerprint);
					return finished.Clone();
				}

				if (!RealTime && request.ExpectedTick != World.WorldTick)
					return Reject("stale_tick");

				// Synchronous play has exactly one distinct decision per player
				// per tick. Rejected proposals do not count, allowing the
				// runner's explicitly audited empty fallback; cached retries
				// return earlier.
				if (!RealTime && player.LastSubmittedTick == World.WorldTick)
					return Reject("already_submitted_for_tick");

				if (player.Pending.Count >= MaxPendingBatches)
					return Reject("queue_full");

				var commands = request.Commands.ToList();
				var results = player.Handler.ValidateCommands(commands);
				var response = new RLProto.SubmitMatchActionsResponse
				{
					Tick = World.WorldTick,
					SubmittedTick = World.WorldTick,
				};
				response.Results.AddRange(results);

				// Per-command acceptance: a rejected command must not block the
				// rest of a batch. Queue only validated commands, preserving
				// original indexes for later execution receipts.
				var accepted = new List<RLProto.Command>();
				var indexes = new List<int>();
				for (var i = 0; i < commands.Count; i++)
				{
					if (!results[i].Accepted)
						continue;

					var command = commands[i];
					if (command.Action == RLProto.ActionType.Build || command.Action == RLProto.ActionType.PlaceBuilding)
					{
						var item = command.ItemType ?? "";
						if (string.IsNullOrEmpty(item))
						{
							results[i].Accepted = false;
							results[i].Reason = "missing_item_type";
							continue;
						}

						// Hold the item briefly after submission. A stale
						// observation can still show the previous production
						// list, so clearing the guard immediately would let the
						// same building be queued several times.
						if (player.BuildCooldownUntil.TryGetValue(item, out var until) && until > World.WorldTick)
						{
							results[i].Accepted = false;
							results[i].Reason = "duplicate_pending";
							continue;
						}

						player.BuildCooldownUntil[item] = World.WorldTick + 60;
					}

					accepted.Add(command);
					indexes.Add(i);
				}

				if (commands.Count > 0 && accepted.Count == 0)
				{
					var invalid = Reject("invalid_command");
					invalid.Results.AddRange(results);
					CacheResult(player, request.RequestId, invalid, fingerprint);
					return invalid.Clone();
				}

				if (accepted.Count > 0)
				{
					player.Pending.Enqueue(new PendingCommandBatch
					{
						RequestId = request.RequestId,
						Commands = accepted,
						OriginalIndexes = indexes,
						SubmittedTick = World.WorldTick,
						ExpectedTick = request.ExpectedTick,
						ReceivedUtc = DateTime.UtcNow,
					});
				}

				player.LastSubmittedTick = World.WorldTick;
				response.Accepted = true;
				response.Reason = "queued";
				CacheResult(player, request.RequestId, response, fingerprint);

				var staleness = request.ExpectedTick > 0 ? World.WorldTick - request.ExpectedTick : 0;
				Log.Write("rl-bridge", $"Match {SessionId} queued {request.RequestId} for {player.PlayerId} at tick {World.WorldTick} (expected {request.ExpectedTick}, staleness {staleness}): {accepted.Count}/{commands.Count} commands");
				return response.Clone();
			}
		}

		RLProto.SubmitMatchActionsResponse Reject(string reason)
		{
			return new RLProto.SubmitMatchActionsResponse
			{
				Accepted = false,
				Reason = reason,
				Tick = World.WorldTick,
				SubmittedTick = World.WorldTick,
			};
		}

		static bool TakeRequestToken(MatchPlayer player)
		{
			// Environment.TickCount64 is a process-monotonic millisecond clock.
			var now = Environment.TickCount64;
			if (player.LastRateMs <= 0)
				player.LastRateMs = now;

			var elapsed = Math.Max(0, now - player.LastRateMs) / 1000.0;
			player.LastRateMs = now;
			player.RateTokens = Math.Min(RequestBurst, player.RateTokens + elapsed * RequestRatePerSecond);
			if (player.RateTokens < 1)
				return false;

			player.RateTokens -= 1;
			return true;
		}

		static void CacheResult(MatchPlayer player, string requestId, RLProto.SubmitMatchActionsResponse response, string fingerprint)
		{
			if (string.IsNullOrEmpty(requestId))
				return;

			player.RequestCache[requestId] = response;
			player.RequestFingerprints[requestId] = fingerprint;
		}

		public RLProto.AdvanceMatchResponse AdvanceSynchronous(RLProto.AdvanceMatchRequest request)
		{
			// Immutable admission checks never need the simulation lock.
			var preflight = new RLProto.AdvanceMatchResponse();
			if (RealTime)
				return SyncReject(preflight, "real_time_match");
			if (string.IsNullOrEmpty(request.RequestId))
				return SyncReject(preflight, "missing_request_id");
			if (request.RequestId.Length > MatchRequestRules.MaxRequestIdLength)
				return SyncReject(preflight, "request_id_too_long");
			if (request.Ticks <= 0 || request.Ticks > 5000)
				return SyncReject(preflight, "invalid_tick_budget");

			lock (sync)
			{
				var response = new RLProto.AdvanceMatchResponse();

				var fingerprint = $"{request.Ticks}|{request.ExpectedTick}";
				if (SyncStepCache.TryGetValue(request.RequestId, out var cached))
				{
					if (!string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
						return SyncReject(response, "request_id_conflict");
					return cached.Response.Clone();
				}

				if (SyncStepTombstones.TryGetValue(request.RequestId, out var tombstoneFingerprint))
				{
					if (!string.Equals(tombstoneFingerprint, fingerprint, StringComparison.Ordinal))
						return SyncReject(response, "request_id_conflict");
					return SyncReject(response, "step_result_expired");
				}

				if (SyncStepTombstones.Count >= MaxSyncStepTombstones)
					return SyncReject(response, "request_cache_full");

				if (done)
				{
					var finished = SyncReject(response, "match_done");
					finished.Tick = World.WorldTick;
					finished.Done = true;
					finished.Winner = winner;
					finished.EndReason = endReason;
					finished.Truncated = truncated;
					finished.TechnicalFailure = technical;
					finished.FailureReason = failureReason;
					CacheSyncStep(request.RequestId, fingerprint, finished);
					return finished.Clone();
				}

				if (request.ExpectedTick != World.WorldTick)
					return SyncReject(response, "stale_tick");

				foreach (var player in Players)
				{
					if (player.LastSubmittedTick != World.WorldTick)
						return SyncReject(response, "barrier_not_ready");
				}

				try
				{
					for (var i = 0; i < request.Ticks; i++)
					{
						ApplyPendingActionsLocked();
						TickOnceLocked();
						CheckEndLocked();
						if (done)
							break;
					}

					if (!PublishLocked())
					{
						// PublishLocked has already converted this to a technical
						// terminal state with explicit unavailable snapshots.
					}

					response.Accepted = true;
					response.Reason = "advanced";
					response.Tick = World.WorldTick;
					response.Done = done;
					response.Winner = winner;
					response.EndReason = endReason;
					response.Truncated = truncated;
					response.TechnicalFailure = technical;
					response.FailureReason = failureReason;
					response.Observations.AddRange(Players.Select(BuildObservationResponseLocked));
					CacheSyncStep(request.RequestId, fingerprint, response);
					return response.Clone();
				}
				catch (Exception e)
				{
					// A step may have advanced some ticks before failing. Never
					// let an identical retry execute that work a second time.
					Log.Write("rl-bridge", $"Match {SessionId} synchronous step {request.RequestId} failed: {e}");
					MarkTechnicalLocked("sync_step_failed");
					try { PublishLocked(); }
					catch (Exception publishError)
					{
						Log.Write("rl-bridge", $"Match {SessionId} failed to publish step failure: {publishError}");
					}

					var failed = new RLProto.AdvanceMatchResponse
					{
						Accepted = true,
						Reason = "technical_failure",
						Tick = World.WorldTick,
						Done = true,
						Winner = "",
						EndReason = endReason,
						Truncated = true,
						TechnicalFailure = true,
						FailureReason = failureReason,
					};
					foreach (var player in Players)
						failed.Observations.Add(BuildObservationResponseLocked(player));
					CacheSyncStep(request.RequestId, fingerprint, failed);
					return failed.Clone();
				}
			}
		}

		static RLProto.AdvanceMatchResponse SyncReject(RLProto.AdvanceMatchResponse response, string reason)
		{
			response.Accepted = false;
			response.Reason = reason;
			return response;
		}

		void CacheSyncStep(string requestId, string fingerprint, RLProto.AdvanceMatchResponse response)
		{
			if (string.IsNullOrEmpty(requestId))
				return;

			var clone = response.Clone();
			var bytes = clone.CalculateSize();
			if (bytes > MaxSyncStepBytes)
			{
				// Never retain an unbounded payload. The tombstone still makes a
				// retry safe: it is rejected, never re-executed.
				SyncStepTombstones[requestId] = fingerprint;
				return;
			}

			while (SyncStepCache.Count > 0 &&
				(SyncStepCacheBytes + bytes > MaxSyncStepBytes || SyncStepCache.Count >= MaxCachedRequests))
			{
				var oldest = SyncStepOrder.First.Value;
				SyncStepOrder.RemoveFirst();
				if (SyncStepCache.TryGetValue(oldest, out var evicted))
				{
					SyncStepCacheBytes -= evicted.Response.CalculateSize();
					SyncStepCache.Remove(oldest);
					SyncStepTombstones[oldest] = evicted.Fingerprint;
				}
			}

			SyncStepCache[requestId] = (fingerprint, clone);
			SyncStepOrder.AddLast(requestId);
			SyncStepCacheBytes += bytes;
		}

		public RLProto.GetMatchReceiptsResponse GetReceipts(string playerId, long afterSequence)
		{
			lock (sync)
			{
				var response = new RLProto.GetMatchReceiptsResponse();
				var player = Players.FirstOrDefault(p => string.Equals(p.PlayerId, playerId, StringComparison.Ordinal));
				if (player == null)
					return response;

				foreach (var receipt in player.Receipts)
				{
					if (receipt.Sequence <= afterSequence)
						continue;

					response.Receipts.Add(receipt.Clone());
					response.NextSequence = receipt.Sequence;
				}

				return response;
			}
		}

		public bool BeginClose()
		{
			lock (lifecycle)
			{
				if (closing)
					return false;
				closing = true;
				Monitor.PulseAll(lifecycle);
				return true;
			}
		}

		public bool IsClosing
		{
			get { lock (lifecycle) return closing; }
		}

		public bool IsAborting => aborting;

		public bool TryEnterOperation()
		{
			lock (lifecycle)
			{
				if (closing || aborting)
					return false;
				activeOperations++;
				return true;
			}
		}

		/// <summary>
		/// Enter a read-only terminal-observation/state operation. Reads remain
		/// available while an abort drains so the runner can collect the final
		/// snapshot, but closing still rejects them once disposal begins.
		/// </summary>
		public bool TryEnterReadOperation()
		{
			lock (lifecycle)
			{
				if (closing)
					return false;
				activeOperations++;
				return true;
			}
		}

		public void ExitOperation()
		{
			lock (lifecycle)
			{
				if (activeOperations > 0)
					activeOperations--;
				if (activeOperations == 0)
					Monitor.PulseAll(lifecycle);
			}
		}

		bool WaitForOperations(int timeoutMs)
		{
			lock (lifecycle)
			{
				var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(1, timeoutMs));
				while (activeOperations > 0)
				{
					var left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
					if (left <= 0)
						return false;
					Monitor.Wait(lifecycle, Math.Min(left, 50));
				}

				return true;
			}
		}

		public bool Abort(string reason)
		{
			// Stop admitting mutating work before draining. Unlike Destroy,
			// Abort keeps read-only terminal RPCs available; direct AbortMatch
			// callers still need the final snapshot and receipts.
			lock (lifecycle)
			{
				aborting = true;
				Monitor.PulseAll(lifecycle);
			}

			abortReason = string.IsNullOrEmpty(reason) ? "aborted" : reason;
			stopEvent.Set();

			// Never serialize an observation from the control path. Abort is
			// bounded by both the clock join and the drain of active RPC work.
			var stopped = Stop();
			if (!stopped)
				return false;

			// The match lock is now free (all active operations drained). Mark a
			// technical terminal state without doing unbounded observation work.
			var entered = false;
			try
			{
				entered = Monitor.TryEnter(sync, TimeSpan.FromSeconds(1));
				if (entered)
				{
					if (!done)
						MarkTechnicalLocked(abortReason);
					if (technical)
						PublishUnavailableLocked(abortReason);
				}
			}
			catch (Exception e)
			{
				Log.Write("rl-bridge", $"Match {SessionId} abort state publication failed: {e}");
			}
			finally
			{
				if (entered)
					Monitor.Exit(sync);
			}

			return true;
		}

		/// <summary>Stop the clock and drain in-flight match operations.</summary>
		public bool Stop(int timeoutMs = 10000)
		{
			// Signal without taking the tick lock. The clock may be blocked in
			// serialization while holding that lock; the timeout must still start.
			stopping = true;
			stopEvent.Set();

			var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(1, timeoutMs));
			var thread = clockThread;
			if (thread != null && thread != Thread.CurrentThread)
			{
				try
				{
					while (thread.IsAlive && DateTime.UtcNow < deadline)
					{
						stopEvent.Set();
						if (thread.Join(50))
							break;
					}

					if (thread.IsAlive)
					{
						Log.Write("rl-bridge", $"Match {SessionId} clock did not stop within {timeoutMs}ms; refusing unsafe World disposal");
						return false;
					}
				}
				catch (Exception e)
				{
					Log.Write("rl-bridge", $"Match {SessionId} clock join failed: {e.Message}");
					return false;
				}
			}

			var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
			if (!WaitForOperations(Math.Max(1, remaining)))
			{
				Log.Write("rl-bridge", $"Match {SessionId} operations did not drain within {timeoutMs}ms; refusing unsafe World disposal");
				return false;
			}

			return true;
		}
	}
}

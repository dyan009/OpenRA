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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenRA.FileFormats;
using OpenRA.Network;
using OpenRA.Primitives;
using OpenRA.Support;
using OpenRA.Traits;
using RLProto = OpenRA.Mods.Common.RL;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// Manages multiple concurrent RL game sessions within a single process.
	/// Shares ModData (loaded once) across all sessions. A fixed-size pool of
	/// worker threads processes game ticks — sessions without pending FastAdvance
	/// use zero CPU. Workers are dedicated threads (not the .NET ThreadPool)
	/// to avoid starving gRPC request handling.
	/// </summary>
	public static class RLSessionManager
	{
		static ModData modData;
		static readonly object MapCacheLock = new();
		static readonly object WorldCreateLock = new();
		static readonly object DestroyLock = new();
		static readonly HashSet<string> PreparedMapUids = new();

		/// <summary>Cache resolved MapPreview by map name to avoid repeated MapCache enumeration.</summary>
		static readonly ConcurrentDictionary<string, MapPreview> ResolvedMaps = new();

		static int nextClientIndex = 100;
		static int initFaultConsumed;

		static void MaybeInjectInitFault(string stage)
		{
			var requested = Environment.GetEnvironmentVariable("RL_TEST_INIT_FAULT");
			if (string.IsNullOrEmpty(requested) || !string.Equals(requested, stage, StringComparison.Ordinal))
				return;
			if (Interlocked.Exchange(ref initFaultConsumed, 1) != 0)
				return;
			throw new InvalidOperationException($"injected init fault at {stage}");
		}

		/// <summary>
		/// Per-session state needed for ticking.
		/// </summary>
		internal sealed class SessionState
		{
			public readonly OrderManager OrderManager;
			public readonly World World;
			public readonly ReplayRecorder ReplayRecorder;

			/// <summary>Prevents two concurrent FastAdvance calls from ticking the same World.</summary>
			public readonly SemaphoreSlim TickLock = new(1, 1);

			/// <summary>Track in-flight work so DestroySession can wait for it to finish.</summary>
			public volatile WorkItem ActiveWorkItem;

			public SessionState(OrderManager om, World w, ReplayRecorder replayRecorder = null)
			{
				OrderManager = om;
				World = w;
				ReplayRecorder = replayRecorder;
			}
		}

		/// <summary>Session state registry, keyed by session ID.</summary>
		internal static readonly ConcurrentDictionary<string, SessionState> SessionStates = new();

		/// <summary>Real-time multi-agent matches, keyed by session ID.</summary>
		internal static readonly ConcurrentDictionary<string, MatchState> Matches = new();

		sealed class QuarantinedMatch
		{
			public readonly MatchState Match;
			public readonly DateTime Since = DateTime.UtcNow;
			public int Attempts;
			public QuarantinedMatch(MatchState match) { Match = match; }
		}

		/// <summary>Matches whose worker did not stop within the bounded shutdown
		/// window. Their resources are retained and retried, never disposed live.</summary>
		static readonly ConcurrentDictionary<string, QuarantinedMatch> Quarantined = new();
		static int reaperStarted;

		/// <summary>In-flight session creation state, used for cancellation and
		/// deterministic error propagation to CreateSession.</summary>
		internal sealed class SessionInit
		{
			public readonly CancellationTokenSource Cts = new();
			public readonly ManualResetEventSlim Done = new(false);
			public volatile string Error;
		}

		internal static readonly ConcurrentDictionary<string, SessionInit> SessionInits = new();

		/// <summary>
		/// Work item submitted to the worker pool when FastAdvance is requested.
		/// </summary>
		internal sealed class WorkItem
		{
			public readonly SessionState State;
			public readonly ExternalBotBridge Bridge;
			public readonly TaskCompletionSource<bool> Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

			public WorkItem(SessionState s, ExternalBotBridge b) { State = s; Bridge = b; }
		}

		/// <summary>Bounded work queue. If full, FastAdvance returns RESOURCE_EXHAUSTED.</summary>
		static BlockingCollection<WorkItem> workQueue;
		static Thread[] workers;

		/// <summary>
		/// Initialize with shared ModData. Called once at process start.
		/// Starts the worker pool.
		/// </summary>
		public static void Initialize(ModData md)
		{
			modData = md;
			ExternalBotBridge.MultiSessionMode = true;
			Support.PerfHistory.Disabled = true;

			var workerCount = Environment.ProcessorCount;
			workQueue = new BlockingCollection<WorkItem>(boundedCapacity: workerCount * 4);
			workers = new Thread[workerCount];

			for (var i = 0; i < workerCount; i++)
			{
				workers[i] = new Thread(WorkerLoop)
				{
					IsBackground = true,
					Name = $"RL-Worker-{i}"
				};
				workers[i].Start();
			}

			Log.Write("rl-bridge", $"RLSessionManager initialized: {workerCount} workers, queue capacity {workerCount * 4}");
		}

		/// <summary>
		/// Worker thread loop. Pulls work items and ticks sessions until
		/// their fast-advance is complete.
		/// </summary>
		static void WorkerLoop()
		{
			foreach (var item in workQueue.GetConsumingEnumerable())
			{
				var state = item.State;
				state.ActiveWorkItem = item;
				try
				{
					// Per-session lock: prevents two concurrent FastAdvance calls
					// from ticking the same World simultaneously.
					state.TickLock.Wait();
					try
					{
						TickSession(state, item.Bridge);
					}
					finally
					{
						state.TickLock.Release();
					}

					item.Completed.TrySetResult(true);
				}
				catch (Exception e)
				{
					Log.Write("rl-bridge", $"Worker error: {e}");
					item.Completed.TrySetException(e);
				}
				finally
				{
					state.ActiveWorkItem = null;
				}
			}
		}

		/// <summary>
		/// Submit a tick work item to the worker pool.
		/// Returns the WorkItem so the caller can await completion.
		/// Throws if the queue is full (RESOURCE_EXHAUSTED).
		/// </summary>
		internal static WorkItem SubmitWork(SessionState state, ExternalBotBridge bridge)
		{
			var item = new WorkItem(state, bridge);
			if (!workQueue.TryAdd(item, TimeSpan.Zero))
				return null; // Queue full — caller should return RESOURCE_EXHAUSTED

			return item;
		}

		/// <summary>
		/// Start the gRPC server on the specified port. Blocks until shutdown.
		/// </summary>
		public static void StartGrpcServer(int port)
		{
			Log.Write("rl-bridge", $"Starting multi-session gRPC server on port {port}");
			ExternalBotBridge.StartGrpcServer(port);
		}

		/// <summary>
		/// Create a new game session. Returns the session_id immediately;
		/// the game world is created asynchronously on a background thread.
		/// FastAdvance will wait for the bridge to activate before proceeding.
		/// </summary>
		public static string CreateSession(string mapName, string bots, int seed, RLProto.MatchConfig matchConfig = null)
		{
			var sessionId = Guid.NewGuid().ToString("N")[..12];
			Log.Write("rl-bridge", $"Creating session {sessionId}: map={mapName}, bots={bots}, seed={seed}");

			var init = new SessionInit();
			SessionInits[sessionId] = init;

			var thread = new Thread(() =>
			{
				try
				{
					InitSession(sessionId, mapName, bots, seed, matchConfig, init.Cts.Token);
				}
				catch (OperationCanceledException)
				{
					init.Error = "cancelled";
					Log.Write("rl-bridge", $"Session {sessionId} initialization cancelled");
				}
				catch (Exception e)
				{
					init.Error = e.Message;
					Log.Write("rl-bridge", $"Session {sessionId} init failed: {e}");
				}
				finally
				{
					init.Done.Set();
				}
			})
			{
				IsBackground = true,
				Name = $"RL-Init-{sessionId}"
			};
			thread.Start();

			return sessionId;
		}

		/// <summary>
		/// Wait until a real-time match has been constructed and has at least
		/// one published player list. Used by CreateSession for match requests.
		/// </summary>
		public static RLProto.MatchStateResponse WaitForMatch(
			string sessionId, CancellationToken ct, out string error, int timeoutMs = 120000)
		{
			var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
			error = null;
			while (DateTime.UtcNow < deadline)
			{
				if (ct.IsCancellationRequested)
				{
					error = "cancelled";
					return null;
				}

				if (SessionInits.TryGetValue(sessionId, out var init) && !string.IsNullOrEmpty(init.Error))
				{
					error = init.Error;
					return null;
				}

				if (Matches.TryGetValue(sessionId, out var match))
				{
					if (match.IsReady)
						return match.GetState();

					if (match.IsDone)
					{
						var state = match.GetState();
						error = string.IsNullOrEmpty(state.FailureReason)
							? $"match ended before it became ready ({state.EndReason})"
							: state.FailureReason;
						return null;
					}
				}

				ct.WaitHandle.WaitOne(50);
			}

			error = "timed out waiting for the match to become ready";
			return null;
		}

		/// <summary>
		/// Destroy a session and clean up its resources.
		/// </summary>
		public static void DestroySession(string sessionId)
		{
			// Serializing destroy makes concurrent duplicate requests idempotent
			// and prevents a second caller from reaching legacy SessionStates
			// disposal while the first is draining/quarantining the match.
			lock (DestroyLock)
				DestroySessionLocked(sessionId);
		}

		static void DestroySessionLocked(string sessionId)
		{
			if (Quarantined.TryGetValue(sessionId, out var quarantined))
			{
				if (quarantined.Match.Stop())
				{
					if (Quarantined.TryRemove(sessionId, out _))
						FinalizeMatch(sessionId, quarantined.Match);
				}

				return;
			}

			if (SessionInits.TryGetValue(sessionId, out var init))
			{
				try { init.Cts.Cancel(); }
				catch (Exception e) { Log.Write("rl-bridge", $"Session {sessionId} cancel failed: {e.Message}"); }

				if (!init.Done.Wait(TimeSpan.FromSeconds(15)))
				{
					Log.Write("rl-bridge", $"Session {sessionId} init did not finish cancelling within 15s; retaining resources");
					return;
				}

				SessionInits.TryRemove(sessionId, out _);
			}

			// Initialization may have quarantined a match while cancellation
			// was in flight. Never fall through to legacy World disposal then.
			if (Quarantined.TryGetValue(sessionId, out var initQuarantined))
			{
				var initStopped = false;
				try { initStopped = initQuarantined.Match.Stop(); }
				catch (Exception e) { Log.Write("rl-bridge", $"Quarantined match {sessionId} stop error: {e.Message}"); }
				if (initStopped && Quarantined.TryRemove(sessionId, out _))
					FinalizeMatch(sessionId, initQuarantined.Match);
				return;
			}

			if (Matches.TryGetValue(sessionId, out var match))
			{
				// Reject all new match RPCs before stopping. Existing operations
				// are drained by Stop; only then may resources be disposed.
				match.BeginClose();
				var stopped = false;
				try { stopped = match.Abort("aborted"); }
				catch (Exception e) { Log.Write("rl-bridge", $"Match {sessionId} abort failed: {e.Message}"); }

				if (!stopped)
				{
					// Do not remove SessionStates or deactivate bridges while the
					// clock/active RPC may still touch them. The reaper owns
					// final disposal and new work is already rejected.
					Matches.TryRemove(sessionId, out _);
					Quarantined[sessionId] = new QuarantinedMatch(match);
					EnsureReaper();
					Log.Write("rl-bridge", $"Session {sessionId} match still has active work; quarantined for retry");
					return;
				}

				Matches.TryRemove(sessionId, out _);
				FinalizeMatch(sessionId, match);
				return;
			}

			if (ExternalBotBridge.Sessions.TryGetValue(sessionId, out var bridge))
				bridge.Deactivate();

			if (SessionStates.TryRemove(sessionId, out var state))
			{
				// Wait for any in-flight work to finish before disposing
				var activeWork = state.ActiveWorkItem;
				if (activeWork != null)
				{
					try { activeWork.Completed.Task.Wait(TimeSpan.FromSeconds(10)); }
					catch { /* timeout or cancelled — proceed with dispose */ }
				}

				// Record the final tick before the world is disposed so replay
				// metadata reports the correct duration / progress bar.
				if (state.ReplayRecorder?.Metadata?.GameInfo != null && state.World != null)
					state.ReplayRecorder.Metadata.GameInfo.FinalGameTick = state.World.WorldTick;

				try { state.ReplayRecorder?.Dispose(); }
				catch { /* best effort */ }

				try
				{
					state.World?.Dispose();
				}
				catch (Exception e)
				{
					Log.Write("rl-bridge", $"Error disposing world for {sessionId}: {e.Message}");
				}

				try
				{
					state.OrderManager?.Dispose();
				}
				catch (Exception e)
				{
					Log.Write("rl-bridge", $"Error disposing OrderManager for {sessionId}: {e.Message}");
				}
			}

			Log.Write("rl-bridge", $"Session {sessionId} destroyed");
		}

		static void FinalizeMatch(string sessionId, MatchState match)
		{
			if (match.ReplayRecorder?.Metadata?.GameInfo != null)
				match.ReplayRecorder.Metadata.GameInfo.FinalGameTick = match.World.WorldTick;

			foreach (var player in match.Players)
			{
				try { player.Bridge.DeactivateForMatch(); }
				catch (Exception e) { Log.Write("rl-bridge", $"Match {sessionId} bridge cleanup failed: {e.Message}"); }
			}

			SessionStates.TryRemove(sessionId, out _);

			try { match.ReplayRecorder?.Dispose(); }
			catch (Exception e) { Log.Write("rl-bridge", $"Error disposing match replay for {sessionId}: {e.Message}"); }

			try { match.World?.Dispose(); }
			catch (Exception e) { Log.Write("rl-bridge", $"Error disposing match world for {sessionId}: {e}"); }

			try { match.OrderManager?.Dispose(); }
			catch (Exception e) { Log.Write("rl-bridge", $"Error disposing match OrderManager for {sessionId}: {e.Message}"); }

			Log.Write("rl-bridge", $"Session {sessionId} match destroyed");
		}

		static void EnsureReaper()
		{
			if (Interlocked.Exchange(ref reaperStarted, 1) != 0)
				return;

			new Thread(() =>
			{
				while (true)
				{
					Thread.Sleep(1000);
					foreach (var entry in Quarantined.ToArray())
					{
						var id = entry.Key;
						var item = entry.Value;
						item.Attempts++;
						var stopped = false;
						try { stopped = item.Match.Stop(); }
						catch (Exception e) { Log.Write("rl-bridge", $"Quarantined match {id} stop error: {e.Message}"); }

						if (stopped)
						{
							if (Quarantined.TryRemove(id, out _))
								FinalizeMatch(id, item.Match);
							continue;
						}

						if ((DateTime.UtcNow - item.Since).TotalMinutes >= 5)
							Log.Write("rl-bridge", $"Quarantined match {id} still running after 5 minutes; retaining resources");
					}

					if (Quarantined.IsEmpty)
					{
						Interlocked.Exchange(ref reaperStarted, 0);
						if (Quarantined.IsEmpty)
							return;
						Interlocked.Exchange(ref reaperStarted, 1);
					}
				}
			})
			{
				IsBackground = true,
				Name = "RL-Match-Reaper"
			}.Start();
		}

		/// <summary>
		/// Tick a session's game forward until fast-advance completes or game ends.
		/// Called by worker threads, not by gRPC threads.
		/// </summary>
		static void TickSession(SessionState state, ExternalBotBridge bridge)
		{
			var orderManager = state.OrderManager;
			var world = state.World;

			var tickCount = 0;
			var maxTicks = 10000; // Safety limit

			while (!world.IsGameOver && !bridge.SessionDone.IsSet && tickCount < maxTicks)
			{
				orderManager.LastTickTime.Value = 0;

				Sync.RunUnsynced(false, world, () =>
				{
					orderManager.TickImmediate();
					return true;
				});

				var didTick = orderManager.TryTick();
				if (didTick)
					world.Tick();

				tickCount++;

				// Once fast-forward is done, stop ticking
				if (!orderManager.IsFastForwarding)
					break;
			}

			if (tickCount >= maxTicks)
				Log.Write("rl-bridge", $"TickSession: safety limit reached after {maxTicks} ticks!");
		}

		/// <summary>
		/// Initialize a game session: create World, find bridge, register state.
		/// The calling thread exits after this returns — no persistent tick loop.
		/// </summary>
		static void InitSession(
			string sessionId, string mapName, string bots, int seed,
			RLProto.MatchConfig matchConfig, CancellationToken ct)
		{
			ct.ThrowIfCancellationRequested();

			MapPreview mapPreview = null;
			Map map = null;
			EchoConnection connection = null;
			OrderManager orderManager = null;
			World world = null;
			ReplayRecorder replayRecorder = null;
			SessionState sessionState = null;
			MatchState match = null;
			var stateRegistered = false;
			var matchRegistered = false;
			var bridges = new List<ExternalBotBridge>();

			try
			{
				// 1. Resolve map (cached — only first request per map name hits MapCache).
				//    MapCache.GetEnumerator() calls UpdateMaps() which mutates collections,
				//    so all MapCache access must be serialized via MapCacheLock.
				mapPreview = ResolvedMaps.GetOrAdd(mapName, name =>
				{
					lock (MapCacheLock)
					{
						var mp = modData.MapCache
							.FirstOrDefault(m => m.Status == MapStatus.Available &&
								(Path.GetFileName(m.Path) == name || m.Uid == name));

						if (mp == null)
						{
							Log.Write("rl-bridge", $"Session {sessionId}: Map '{name}' not in cache, loading single map...");
							foreach (var kv in modData.MapCache.MapLocations)
							{
								if (kv.Key.Contains(name))
								{
									modData.MapCache.LoadMap(name, kv.Key, kv.Value, null);
									break;
								}
							}

							mp = modData.MapCache
								.FirstOrDefault(m => m.Status == MapStatus.Available &&
									(Path.GetFileName(m.Path) == name || m.Uid == name));

							if (mp == null)
							{
								Log.Write("rl-bridge", $"Session {sessionId}: Single-file load failed, full rescan...");
								modData.MapCache.LoadMaps(modData);
								mp = modData.MapCache
									.FirstOrDefault(m => m.Status == MapStatus.Available &&
										(Path.GetFileName(m.Path) == name || m.Uid == name));
							}
						}

						return mp;
					}
				});

				if (mapPreview == null)
				{
					Log.Write("rl-bridge", $"Session {sessionId}: Map '{mapName}' not found");
					ResolvedMaps.TryRemove(mapName, out _);
					throw new InvalidOperationException($"map '{mapName}' not found");
				}

				ct.ThrowIfCancellationRequested();
				MaybeInjectInitFault("after_map_resolve");

				// 2. Load map from disk (per-session — each needs its own Map instance)
				map = mapPreview.ToMap();
				MaybeInjectInitFault("after_map_load");
				Log.Write("rl-bridge", $"Session {sessionId}: Map loaded from {mapPreview.Path}, {map.ActorDefinitions.Count()} actor defs");

				// 3. PrepareMap — must run for every map (sprite sequences are map-specific,
				//    and randomized scenarios produce unique map UIDs every time).
				lock (WorldCreateLock)
					modData.PrepareMap(map);

				ct.ThrowIfCancellationRequested();

				// 4. Create isolated OrderManager with EchoConnection (no network)
				connection = new EchoConnection();
				orderManager = new OrderManager(connection);

				// 5. Build LobbyInfo with map slots and bot assignments
				SetupLobbyInfo(orderManager, mapPreview, map, bots, seed);
				var resolvedSeed = orderManager.LobbyInfo.GlobalSettings.RandomSeed;

				// 6. World creation + LoadComplete (serialized — traits access shared state).
				ct.ThrowIfCancellationRequested();
				Log.Write("rl-bridge", $"Session {sessionId}: Creating world");
				lock (WorldCreateLock)
				{
					try
					{
						Game.OrderManager = orderManager;
						ExternalBotBridge.NextSessionId = sessionId;
						world = orderManager.World = new World(map, modData, orderManager, WorldType.Regular);
						orderManager.World.LoadComplete(null);

						replayRecorder = CreateReplayRecorder(sessionId, world, orderManager, mapPreview);

						// A normal server sends a SyncInfo handshake and StartGame order
						// before frame 1. The EchoConnection does not generate these, so
						// write them directly to the recorder. They must precede the
						// bootstrap frame-1 packet emitted by StartGame.
						if (replayRecorder != null)
						{
							replayRecorder.ReceiveFrame(0, 0,
								Order.FromTargetString("SyncInfo", orderManager.LobbyInfo.Serialize(), true).Serialize());
							replayRecorder.ReceiveFrame(0, 0,
								Order.FromTargetString("StartGame", "", true).Serialize());
							connection.StartRecording(replayRecorder);
						}

						orderManager.StartGame();
					}
					finally
					{
						ExternalBotBridge.NextSessionId = null;
					}
				}

				MaybeInjectInitFault("after_world");
				ct.ThrowIfCancellationRequested();

				// 7. Register session state before the bridge becomes visible to gRPC.
				sessionState = new SessionState(orderManager, world, replayRecorder);
				SessionStates[sessionId] = sessionState;
				stateRegistered = true;

				// 8. Find every ExternalBotBridge. A real-time match has two
				// externally controlled players sharing this World; a legacy
				// session has exactly one.
				foreach (var player in world.Players)
				{
					var b = player.PlayerActor.TraitOrDefault<ExternalBotBridge>();
					if (b != null && b.IsEnabled)
						bridges.Add(b);
				}

				if (bridges.Count == 0)
					throw new InvalidOperationException("no external bot bridge found for this session");

				if (matchConfig != null)
				{
					if (bridges.Count < 2)
						throw new InvalidOperationException($"two-agent match requires 2 external players, found {bridges.Count}");

					ct.ThrowIfCancellationRequested();
					match = new MatchState(sessionId, world, orderManager, replayRecorder, bridges,
						matchConfig, resolvedSeed, mapName, mapPreview.Path, ComputeMapHash(mapPreview, map));
					MaybeInjectInitFault("before_match_start");

					ct.ThrowIfCancellationRequested();
					if (!match.Start())
						throw new InvalidOperationException("initial match observation failed");

					// Publish only after Start succeeds. DestroySession cannot
					// race a registered-but-unstarted match.
					Matches[sessionId] = match;
					matchRegistered = true;
					MaybeInjectInitFault("after_match_register");

					if (ct.IsCancellationRequested)
						throw new OperationCanceledException(ct);

					SessionInits.TryRemove(sessionId, out _);
					Log.Write("rl-bridge", $"Session {sessionId}: {(match.RealTime ? "real-time" : "synchronous")} match ready ({match.Players.Length} players, seed {resolvedSeed})");
					return;
				}

				// Legacy single-agent session: first enabled bridge is the owner.
				var bridge = bridges[0];
				var actualId = bridge.SessionId;
				if (actualId != sessionId)
				{
					ExternalBotBridge.Sessions.TryRemove(actualId, out _);
					ExternalBotBridge.Sessions[sessionId] = bridge;
				}

				SessionInits.TryRemove(sessionId, out _);
				Log.Write("rl-bridge", $"Session {sessionId}: Ready (init thread exiting)");
				return;
			}
			catch
			{
				if (matchRegistered)
					Matches.TryRemove(sessionId, out _);

				var stopped = true;
				if (match != null)
				{
					match.BeginClose();
					try { stopped = match.Stop(); }
					catch (Exception e)
					{
						Log.Write("rl-bridge", $"Session {sessionId}: failed to stop match during init cleanup: {e.Message}");
						stopped = false;
					}
				}

				if (!stopped)
				{
					// The clock may still touch these resources. Retain ownership
					// and let the reaper finalize only after a successful stop.
					Quarantined[sessionId] = new QuarantinedMatch(match);
					EnsureReaper();
					throw;
				}

				if (stateRegistered)
					SessionStates.TryRemove(sessionId, out _);

				foreach (var b in bridges)
				{
					try { b.DeactivateForMatch(); }
					catch { /* best effort */ }
				}

				if (replayRecorder?.Metadata?.GameInfo != null && world != null)
					replayRecorder.Metadata.GameInfo.FinalGameTick = world.WorldTick;

				try { replayRecorder?.Dispose(); }
				catch { /* best effort */ }

				try { world?.Dispose(); }
				catch (Exception e) { Log.Write("rl-bridge", $"Session {sessionId}: cleanup world failed: {e.Message}"); }

				try { orderManager?.Dispose(); }
				catch (Exception e) { Log.Write("rl-bridge", $"Session {sessionId}: cleanup OrderManager failed: {e.Message}"); }

				try { (connection as IDisposable)?.Dispose(); }
				catch { /* best effort */ }

				throw;
			}
		}

		static string ComputeMapHash(MapPreview preview, Map map)
		{
			try
			{
				if (!string.IsNullOrEmpty(preview.Path) && File.Exists(preview.Path))
				{
					using var stream = File.OpenRead(preview.Path);
					return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
				}

				var actorDefs = string.Join("\n", map.ActorDefinitions
					.Select(n => n.Value.Value + ":" + n.Value.Nodes.Count()));
				var canonical = $"map-v1|{map.Uid}|{map.Title}|{map.MapSize.Width}x{map.MapSize.Height}|{actorDefs}";
				return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
					System.Text.Encoding.UTF8.GetBytes(canonical)));
			}
			catch (Exception e)
			{
				Log.Write("rl-bridge", $"Map hash failed for {preview.Path}: {e.Message}");
				return "";
			}
		}

		static bool RecordReplaysEnabled()
		{
			var value = Environment.GetEnvironmentVariable("RECORD_REPLAYS");
			if (string.IsNullOrWhiteSpace(value))
				return true;

			return value.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
		}

		static ReplayRecorder CreateReplayRecorder(string sessionId, World world, OrderManager orderManager, MapPreview mapPreview)
		{
			if (!RecordReplaysEnabled())
				return null;

			try
			{
				var gameInfo = new GameInformation
				{
					Mod = modData.Manifest.Id,
					Version = modData.Manifest.Metadata.Version,
					MapUid = mapPreview.Uid,
					MapTitle = mapPreview.Title,
					StartTimeUtc = DateTime.UtcNow,
				};

				foreach (var player in world.Players)
					gameInfo.AddPlayer(player, orderManager.LobbyInfo);

				var recorder = new ReplayRecorder(() => Game.TimestampedFilename(extra: "-" + sessionId));
				recorder.Metadata = new ReplayMetadata(gameInfo);
				Log.Write("rl-bridge", $"Session {sessionId}: recording replay");
				return recorder;
			}
			catch (Exception e)
			{
				Log.Write("rl-bridge", $"Session {sessionId}: replay setup failed: {e.Message}");
				return null;
			}
		}

		/// <summary>
		/// Build LobbyInfo for a game session with the specified bot configuration.
		/// </summary>
		static void SetupLobbyInfo(OrderManager orderManager, MapPreview mapPreview, Map map, string botsConfig, int seed)
		{
			var lobbyInfo = orderManager.LobbyInfo;

			lobbyInfo.GlobalSettings.Map = mapPreview.Uid;
			lobbyInfo.GlobalSettings.RandomSeed = seed != 0 ? seed : new MersenneTwister().Next();
			lobbyInfo.GlobalSettings.EnableSingleplayer = true;

			var mapPlayers = new MapPlayers(map.PlayerDefinitions);
			lobbyInfo.Slots.Clear();
			foreach (var kv in mapPlayers.Players.Where(p => p.Value.Playable))
			{
				lobbyInfo.Slots[kv.Key] = new Session.Slot
				{
					PlayerReference = kv.Key,
					Closed = false,
					AllowBots = kv.Value.AllowBots,
					LockFaction = kv.Value.LockFaction,
					LockColor = kv.Value.LockColor,
					LockTeam = kv.Value.LockTeam,
					LockHandicap = kv.Value.LockHandicap,
					LockSpawn = kv.Value.LockSpawn,
					Required = kv.Value.Required,
				};
			}

			var hostClient = new Session.Client
			{
				Index = connection_LocalClientId(),
				Name = "RL-Host",
				State = Session.ClientState.Ready,
				Faction = "Random",
				SpawnPoint = 0,
				Team = 0,
				IsAdmin = true,
			};
			lobbyInfo.Clients.Add(hostClient);

			if (!string.IsNullOrEmpty(botsConfig))
			{
				var botInfos = mapPreview.PlayerActorInfo.TraitInfos<IBotInfo>().ToList();
				var rng = new MersenneTwister();

				foreach (var entry in botsConfig.Split(','))
				{
					var parts = entry.Trim().Split(':');
					if (parts.Length != 2)
						continue;

					var slotName = parts[0];
					var botType = parts[1];

					if (!lobbyInfo.Slots.ContainsKey(slotName))
					{
						Log.Write("rl-bridge", $"Slot '{slotName}' not found in map, skipping bot");
						continue;
					}

					var botInfo = botInfos.FirstOrDefault(b => b.Type == botType);
					if (botInfo == null)
					{
						Log.Write("rl-bridge", $"Bot type '{botType}' not found, skipping");
						continue;
					}

					var clientIndex = Interlocked.Increment(ref nextClientIndex);
					var botClient = new Session.Client
					{
						Index = clientIndex,
						Name = botInfo.Name,
						Bot = botType,
						Slot = slotName,
						Faction = "Random",
						SpawnPoint = 0,
						Team = 0,
						Handicap = 0,
						State = Session.ClientState.NotReady,
						BotControllerClientIndex = connection_LocalClientId(),
						Color = Color.FromArgb(rng.Next(256), rng.Next(256), rng.Next(256)),
						PreferredColor = Color.FromArgb(rng.Next(256), rng.Next(256), rng.Next(256)),
					};

					var pr = mapPlayers.Players.GetValueOrDefault(slotName);
					if (pr != null)
						SyncClientToPlayerReference(botClient, pr);

					lobbyInfo.Clients.Add(botClient);
				}
			}

			var options = mapPreview.PlayerActorInfo.TraitInfos<ILobbyOptions>()
				.Concat(mapPreview.WorldActorInfo.TraitInfos<ILobbyOptions>())
				.SelectMany(t => t.LobbyOptions(mapPreview));

			foreach (var o in options)
			{
				lobbyInfo.GlobalSettings.LobbyOptions[o.Id] = new Session.LobbyOptionState
				{
					IsLocked = o.IsLocked,
					Value = o.DefaultValue,
					PreferredValue = o.DefaultValue,
				};
			}
		}

		static int connection_LocalClientId() => 1;

		static void SyncClientToPlayerReference(Session.Client c, PlayerReference pr)
		{
			if (pr == null)
				return;

			if (pr.LockFaction)
				c.Faction = pr.Faction;
			if (pr.LockSpawn)
				c.SpawnPoint = pr.Spawn;
			if (pr.LockTeam)
				c.Team = pr.Team;
			if (pr.LockHandicap)
				c.Handicap = pr.Handicap;

			c.Color = pr.LockColor ? pr.Color : c.PreferredColor;
		}
	}
}

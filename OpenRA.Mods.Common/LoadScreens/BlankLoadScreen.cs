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
using System.Text.Json;
using System.Threading;
using OpenRA.FileFormats;
using OpenRA.FileSystem;
using OpenRA.Mods.Common.FileSystem;
using OpenRA.Mods.Common.Traits;
using OpenRA.Mods.Common.Widgets.Logic;
using OpenRA.Widgets;

namespace OpenRA.Mods.Common.LoadScreens
{
	public class BlankLoadScreen : ILoadScreen
	{
		public LaunchArguments Launch;
		protected IReadOnlyFileSystem fileSystem;
		bool initialized;

		public virtual void Init(Manifest manifest, IReadOnlyFileSystem fileSystem)
		{
			this.fileSystem = fileSystem;
		}

		static void StartReplayExitWatcher(bool fastForward, string checkpointInput, string checkpointOutput)
		{
			var expected = new Dictionary<int, string>();
			if (!string.IsNullOrEmpty(checkpointInput) && File.Exists(checkpointInput))
			{
				foreach (var line in File.ReadLines(checkpointInput))
				{
					if (string.IsNullOrWhiteSpace(line))
						continue;
					try
					{
						using var doc = JsonDocument.Parse(line);
						var root = doc.RootElement;
						if (root.TryGetProperty("tick", out var tick) &&
							root.TryGetProperty("sha256", out var sha))
							expected[tick.GetInt32()] = sha.GetString() ?? "";
					}
					catch (Exception e)
					{
						Log.Write("rl-bridge", $"Ignoring malformed checkpoint line: {e.Message}");
					}
				}
			}

			if (!string.IsNullOrEmpty(checkpointOutput))
			{
				var dir = Path.GetDirectoryName(checkpointOutput);
				if (!string.IsNullOrEmpty(dir))
					Directory.CreateDirectory(dir);
				File.WriteAllText(checkpointOutput, "");
			}

			new Thread(() =>
			{
				var deadline = DateTime.UtcNow.AddMinutes(5);
				var fastForwardApplied = false;
				World checkpointWorld = null;
				var written = new HashSet<int>();
				void OnPostTick(World world)
				{
					if (expected.Count == 0 || string.IsNullOrEmpty(checkpointOutput) ||
						!expected.TryGetValue(world.WorldTick, out var expectedHash) ||
						!written.Add(world.WorldTick))
						return;

					var hash = RLStateCheckpoint.ComputeSha256(world, out var error);
					var line = "{\"tick\":" + world.WorldTick +
						",\"sha256\":\"" + hash +
						"\",\"expected_sha256\":\"" + expectedHash +
						"\",\"match\":" + (hash == expectedHash ? "true" : "false") +
						",\"canonical_version\":\"" + RLStateCheckpoint.CanonicalVersion +
						"\",\"error\":\"" + (error ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}\n";
					File.AppendAllText(checkpointOutput, line);
				}

				while (DateTime.UtcNow < deadline)
				{
					var connection = Game.OrderManager?.Connection as OpenRA.Network.ReplayConnection;
					var world = Game.OrderManager?.World;
					if (world != null && !ReferenceEquals(world, checkpointWorld))
					{
						if (checkpointWorld != null)
							checkpointWorld.PostTick -= OnPostTick;
						checkpointWorld = world;
						world.PostTick += OnPostTick;
					}
					if (fastForward && !fastForwardApplied && world != null)
					{
						world.ReplayTimestep = 1;
						fastForwardApplied = true;
					}
					if (connection != null && world != null && connection.FinalGameTick > 0 &&
						world.WorldTick >= connection.FinalGameTick)
					{
						Log.Write("rl-bridge", $"Replay reached final tick {connection.FinalGameTick}; exiting");
						Console.WriteLine($"REPLAY_REACHED_FINAL_TICK={connection.FinalGameTick}");
						Thread.Sleep(250);
						Game.Exit();
						return;
					}

					Thread.Sleep(50);
				}

				Log.Write("rl-bridge", "Replay auto-exit watcher timed out");
				Game.Exit();
			})
			{
				IsBackground = true,
				Name = "ReplayAutoExit"
			}.Start();
		}

		public virtual void Display()
		{
			if (Game.Renderer == null || initialized)
				return;

			// Draw a black screen
			Game.Renderer.BeginUI();
			Game.Renderer.EndFrame(new NullInputHandler());

			// PERF: draw the screen only once
			initialized = true;
		}

		public virtual void StartGame(Arguments args)
		{
			Launch = new LaunchArguments(args);
			Ui.ResetAll();
			Game.Settings.Save();

			if (!string.IsNullOrEmpty(Launch.Benchmark))
			{
				Console.WriteLine($"Saving benchmark data into {Path.Combine(Platform.SupportDir, "Logs")}");

				Game.BenchmarkMode(Launch.Benchmark);
			}

			// Join a server directly
			var connect = Launch.GetConnectEndPoint();
			if (connect != null)
			{
				Game.LoadShellMap();
				Game.RemoteDirectConnect(connect);
				return;
			}

			// Multi-session RL mode: single process hosts multiple game sessions via gRPC
			if (!string.IsNullOrEmpty(Launch.MultiSession))
			{
				Console.WriteLine("Starting in multi-session RL mode");
				var port = 9999;
				var envPort = Environment.GetEnvironmentVariable("RL_GRPC_PORT");
				if (!string.IsNullOrEmpty(envPort) && int.TryParse(envPort, out var p))
					port = p;
				else if (int.TryParse(Launch.MultiSession, out var lp) && lp > 0)
					port = lp;

				RLSessionManager.Initialize(Game.ModData);

				// Start gRPC server on a background thread (blocks that thread)
				var grpcThread = new Thread(() => RLSessionManager.StartGrpcServer(port))
				{
					IsBackground = true,
					Name = "RL-MultiSession-gRPC"
				};
				grpcThread.Start();

				Console.WriteLine($"Multi-session gRPC server started on port {port}");
				Console.WriteLine("Waiting for CreateSession RPCs...");

				// Block the main thread — the gRPC server runs until process exit.
				// Game.Loop() is not used in multi-session mode.
				grpcThread.Join();
				return;
			}

			// Start a map directly
			if (!string.IsNullOrEmpty(Launch.Map))
			{
				Game.LoadMap(Launch.Map, Launch.Bots);
				return;
			}

			// Load a replay directly
			if (!string.IsNullOrEmpty(Launch.Replay))
			{
				ReplayMetadata replayMeta = null;
				try
				{
					replayMeta = ReplayMetadata.Read(Launch.Replay);
				}
				catch { }

				// Headless games (Game.Platform=Null) don't write replay metadata,
				// so replayMeta may be null even for valid replays from the same engine.
				// When Launch.Replay is set, the user explicitly wants to view a replay,
				// so skip the compatibility dialog and play directly.
				if (replayMeta == null)
				{
					Game.JoinReplay(Launch.Replay);
				}
				else if (ReplayUtils.PromptConfirmReplayCompatibility(replayMeta, Game.ModData, Game.LoadShellMap))
				{
					Game.JoinReplay(Launch.Replay);

					var modID = replayMeta.GameInfo.Mod;
					if (modID != null && modID != Game.ModData.Manifest.Id && Game.Mods.TryGetValue(modID, out var mod))
						Game.InitializeMod(mod, args);
				}

				if (Launch.ReplayAutoExit)
					StartReplayExitWatcher(
						Launch.ReplayFastForward,
						Launch.ReplayCheckpoints,
						Launch.ReplayCheckpointOutput);

				return;
			}

			Game.LoadShellMap();
			Game.Settings.Save();
		}

		protected virtual void Dispose(bool disposing) { }

		public void Dispose()
		{
			Dispose(true);
			GC.SuppressFinalize(this);
		}

		public virtual bool BeforeLoad(ModData modData)
		{
			var graphicSettings = Game.Settings.Graphics;

			// Reset the UI scaling if the user has configured a UI scale that pushes us below the minimum allowed effective resolution
			var minResolution = modData.GetOrCreate<WorldViewportSizes>().MinEffectiveResolution;
			var resolution = Game.Renderer.Resolution;
			if ((resolution.Width < minResolution.Width || resolution.Height < minResolution.Height) && Game.Settings.Graphics.UIScale > 1.0f)
			{
				graphicSettings.UIScale = 1.0f;
				Game.Renderer.SetUIScale(1.0f);
			}

			// Saved settings may have been invalidated by a hardware change
			graphicSettings.VideoDisplay = Game.Renderer.CurrentDisplay;
			if (graphicSettings.GLProfile != GLProfile.Automatic && graphicSettings.GLProfile != Game.Renderer.GLProfile)
				graphicSettings.GLProfile = GLProfile.Automatic;

			if (modData.FileSystemLoader is not IFileSystemExternalContent content)
				return true;

			// Skip content check in headless mode (RL training doesn't need game assets)
			if (Game.IsHeadless)
				return true;

			return !content.InstallContentIfRequired(modData);
		}
	}
}

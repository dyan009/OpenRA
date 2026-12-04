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
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// Canonical, renderer-independent state checkpoint. It is computed on the
	/// simulation thread (live tick or replay PostTick) and covers every actor's
	/// identity/ownership/location/health, player economy/outcome, and the
	/// engine sync hash including synced effects and RNG state.
	/// </summary>
	public static class RLStateCheckpoint
	{
		public const string CanonicalVersion = "m6-state-v1";

		public static string ComputeSha256(World world, out string error)
		{
			error = "";
			try
			{
				var builder = new StringBuilder(64 * 1024);
				builder.Append(CanonicalVersion).Append('|')
					.Append(world.WorldTick.ToString(CultureInfo.InvariantCulture)).Append('|')
					.Append(world.SyncHash().ToString(CultureInfo.InvariantCulture)).Append('\n');

				foreach (var actor in world.Actors.OrderBy(a => a.ActorID))
				{
					var owner = actor.Owner?.InternalName ?? "";
					var effective = actor.EffectiveOwner;
					var effectiveOwner = effective?.Owner?.InternalName ?? "";
					var hp = -1;
					var health = actor.TraitOrDefault<Health>();
					if (health != null)
						hp = health.HP;

					long x = -1;
					long y = -1;
					try
					{
						x = actor.CenterPosition.X;
						y = actor.CenterPosition.Y;
					}
					catch (NullReferenceException)
					{
						// Transitional actors (for example a husk without a
						// placement) still contribute identity and health.
					}

					builder.Append('A').Append('|')
						.Append(actor.ActorID.ToString(CultureInfo.InvariantCulture)).Append('|')
						.Append(actor.Info.Name).Append('|')
						.Append(owner).Append('|')
						.Append(effectiveOwner).Append('|')
						.Append(x.ToString(CultureInfo.InvariantCulture)).Append('|')
						.Append(y.ToString(CultureInfo.InvariantCulture)).Append('|')
						.Append(hp.ToString(CultureInfo.InvariantCulture)).Append('|')
						.Append(actor.IsDead ? '1' : '0').Append('|')
						.Append(actor.IsInWorld ? '1' : '0').Append('\n');
				}

				foreach (var player in world.Players.OrderBy(p => p.InternalName, StringComparer.Ordinal))
				{
					var resources = player.PlayerActor?.TraitOrDefault<PlayerResources>();
					builder.Append('P').Append('|')
						.Append(player.InternalName).Append('|')
						.Append(player.WinState.ToString()).Append('|')
						.Append((resources?.Cash ?? 0).ToString(CultureInfo.InvariantCulture)).Append('|')
						.Append((resources?.Resources ?? 0).ToString(CultureInfo.InvariantCulture)).Append('|')
						.Append((resources?.ResourceCapacity ?? 0).ToString(CultureInfo.InvariantCulture)).Append('\n');
				}

				return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
			}
			catch (Exception e)
			{
				error = e.GetType().Name + ": " + e.Message;
				Log.Write("rl-bridge", $"State checkpoint failed: {e}");
				return "";
			}
		}
	}
}

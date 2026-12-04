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
using OpenRA.Traits;
using RLProto = OpenRA.Mods.Common.RL;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// Converts protobuf AgentAction commands into OpenRA Orders and queues them via IBot.
	/// </summary>
	public sealed class ActionHandler
	{
		readonly World world;
		readonly Player player;

		public ActionHandler(World world, Player player)
		{
			this.world = world;
			this.player = player;
		}

		/// <summary>
		/// True when the actor exists and is controlled by this handler's player.
		/// This is the engine-side ownership boundary for multi-agent matches.
		/// </summary>
		bool IsOwned(Actor actor)
		{
			return actor != null && !actor.IsDead && actor.IsInWorld && actor.Owner == player;
		}

		/// <summary>
		/// True when the player is allowed to know about / target this actor.
		/// Own and allied actors are always allowed; otherwise require shroud visibility.
		/// Do not distinguish "dead" from "hidden" in RPC error messages.
		/// </summary>
		bool IsTargetable(Actor actor)
		{
			if (actor == null || actor.IsDead || !actor.IsInWorld)
				return false;

			if (actor.Owner == player || player.IsAlliedWith(actor.Owner))
				return true;

			// A visible disguise presents an apparent owner. A spy disguised as
			// the viewer must not become targetable as an enemy; the generic
			// rejection avoids disclosing its true identity.
			var effective = actor.EffectiveOwner;
			var apparentOwner = effective != null && effective.Disguised && effective.Owner != null
				? effective.Owner
				: actor.Owner;
			if (apparentOwner == player || player.IsAlliedWith(apparentOwner))
				return false;

			return FairObservationRules.CanObserve(
				player.Shroud.IsVisible(actor.CenterPosition),
				actor.CanBeViewedByPlayer(player));
		}

		/// <summary>
		/// Validate a batch without issuing anything. Returns one result per command.
		/// A NO_OP is accepted; FAST_ADVANCE is never accepted in match mode.
		/// </summary>
		public List<RLProto.CommandResult> ValidateCommands(IEnumerable<RLProto.Command> commands)
		{
			var results = new List<RLProto.CommandResult>();
			var index = 0;
			foreach (var command in commands)
			{
				var result = new RLProto.CommandResult { Index = index++, Accepted = false, Reason = "rejected" };
				try
				{
					if (command.Action == RLProto.ActionType.NoOp)
					{
						result.Accepted = true;
						result.Reason = "no_op";
					}
					else if (command.Action == RLProto.ActionType.FastAdvance)
					{
						result.Reason = "fast_advance_not_allowed";
					}
					else if (ConvertCommand(command) != null)
					{
						result.Accepted = true;
						result.Reason = "queued";
					}
				}
				catch (Exception e)
				{
					Log.Write("rl-bridge", $"Command validation error: {e.Message}");
					result.Reason = "invalid";
				}

				results.Add(result);
			}

			return results;
		}

		/// <summary>
		/// Validate all commands, then issue the valid ones directly on the world.
		/// Used by the real-time match clock under the match lock.
		/// </summary>
		public List<RLProto.CommandResult> IssueCommands(IEnumerable<RLProto.Command> commands, IReadOnlyList<int> originalIndexes = null)
		{
			var results = new List<RLProto.CommandResult>();
			var index = 0;
			foreach (var command in commands)
			{
				var resultIndex = originalIndexes != null && index < originalIndexes.Count ? originalIndexes[index] : index;
				index++;
				var result = new RLProto.CommandResult { Index = resultIndex, Accepted = false, Reason = "rejected" };
				try
				{
					if (command.Action == RLProto.ActionType.NoOp)
					{
						result.Accepted = true;
						result.Reason = "no_op";
					}
					else if (command.Action == RLProto.ActionType.FastAdvance)
					{
						result.Reason = "fast_advance_not_allowed";
					}
					else
					{
						var order = ConvertCommand(command);
						if (order != null)
						{
							world.IssueOrder(order);
							result.Accepted = true;
							result.Reason = "queued";
						}
					}
				}
				catch (Exception e)
				{
					Log.Write("rl-bridge", $"Command issue error: {e.Message}");
					result.Reason = "invalid";
				}

				results.Add(result);
			}

			return results;
		}

		public void ProcessAction(RLProto.AgentAction agentAction, IBot bot)
		{
			foreach (var command in agentAction.Commands)
			{
				var order = ConvertCommand(command);
				if (order != null)
					bot.QueueOrder(order);
			}
		}

		Order ConvertCommand(RLProto.Command cmd)
		{
			switch (cmd.Action)
			{
				case RLProto.ActionType.NoOp:
					return null;

				case RLProto.ActionType.Move:
					return CreateMoveOrder(cmd);

				case RLProto.ActionType.AttackMove:
					return CreateAttackMoveOrder(cmd);

				case RLProto.ActionType.Attack:
					return CreateAttackOrder(cmd);

				case RLProto.ActionType.Stop:
					return CreateStopOrder(cmd);

				case RLProto.ActionType.Harvest:
					return CreateHarvestOrder(cmd);

				case RLProto.ActionType.Build:
				case RLProto.ActionType.Train:
					return CreateProductionOrder(cmd);

				case RLProto.ActionType.Deploy:
					return CreateDeployOrder(cmd);

				case RLProto.ActionType.Sell:
					return CreateSellOrder(cmd);

				case RLProto.ActionType.Repair:
					return CreateRepairOrder(cmd);

				case RLProto.ActionType.PlaceBuilding:
					return CreatePlaceBuildingOrder(cmd);

				case RLProto.ActionType.CancelProduction:
					return CreateCancelProductionOrder(cmd);

				case RLProto.ActionType.SetRallyPoint:
					return CreateSetRallyPointOrder(cmd);

				case RLProto.ActionType.Guard:
					return CreateGuardOrder(cmd);

				case RLProto.ActionType.Disguise:
					return CreateDisguiseOrder(cmd);

				case RLProto.ActionType.SetStance:
					return CreateSetStanceOrder(cmd);

				case RLProto.ActionType.EnterTransport:
					return CreateEnterTransportOrder(cmd);

				case RLProto.ActionType.Unload:
					return CreateUnloadOrder(cmd);

				case RLProto.ActionType.PowerDown:
					return CreatePowerDownOrder(cmd);

				case RLProto.ActionType.SetPrimary:
					return CreateSetPrimaryOrder(cmd);

				case RLProto.ActionType.Surrender:
					return new Order("Surrender", player.PlayerActor, false);

				case RLProto.ActionType.FastAdvance:
					// Handled by ExternalBotBridge directly (not an Order)
					return null;

				default:
					Log.Write("rl-bridge", $"Unknown action type: {cmd.Action}");
					return null;
			}
		}

		Order CreateMoveOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			var cell = new CPos(cmd.TargetX, cmd.TargetY);
			if (!world.Map.Contains(cell))
				return null;

			var target = Target.FromCell(world, cell);
			return new Order("Move", subject, target, cmd.Queued);
		}

		Order CreateAttackMoveOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			var cell = new CPos(cmd.TargetX, cmd.TargetY);
			if (!world.Map.Contains(cell))
				return null;

			var target = Target.FromCell(world, cell);
			return new Order("AttackMove", subject, target, cmd.Queued);
		}

		Order CreateAttackOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			if (cmd.TargetActorId != 0)
			{
				var targetActor = world.GetActorById(cmd.TargetActorId);
				if (!IsTargetable(targetActor))
					return null;

				return new Order("Attack", subject, Target.FromActor(targetActor), cmd.Queued);
			}

			// Attack-ground at position
			var cell = new CPos(cmd.TargetX, cmd.TargetY);
			if (!world.Map.Contains(cell))
				return null;

			return new Order("ForceAttack", subject, Target.FromCell(world, cell), cmd.Queued);
		}

		Order CreateStopOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			return new Order("Stop", subject, false);
		}

		Order CreateHarvestOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			if (cmd.TargetX != 0 || cmd.TargetY != 0)
			{
				var cell = new CPos(cmd.TargetX, cmd.TargetY);
				return new Order("Harvest", subject, Target.FromCell(world, cell), cmd.Queued);
			}

			return new Order("Harvest", subject, cmd.Queued);
		}

		Order CreateProductionOrder(RLProto.Command cmd)
		{
			if (string.IsNullOrEmpty(cmd.ItemType))
			{
				Log.Write("rl-bridge", "Production command missing item_type");
				return null;
			}

			// Find a production structure that can build this item
			foreach (var actor in world.ActorsHavingTrait<ProductionQueue>())
			{
				if (actor.Owner != player || actor.IsDead || !actor.IsInWorld)
					continue;

				foreach (var queue in actor.TraitsImplementing<ProductionQueue>())
				{
					foreach (var buildable in queue.BuildableItems())
					{
						if (string.Equals(buildable.Name, cmd.ItemType, StringComparison.OrdinalIgnoreCase))
							return Order.StartProduction(actor, cmd.ItemType, 1, cmd.Queued);
					}
				}
			}

			Log.Write("rl-bridge", $"Cannot produce '{cmd.ItemType}': no capable production structure found");
			return null;
		}

		Order CreateDeployOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			return new Order("DeployTransform", subject, false);
		}

		Order CreateSellOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			return new Order("Sell", subject, false) { IsImmediate = true };
		}

		Order CreateRepairOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			return new Order("RepairBuilding", subject, false) { IsImmediate = true };
		}

		Order CreatePlaceBuildingOrder(RLProto.Command cmd)
		{
			if (string.IsNullOrEmpty(cmd.ItemType))
			{
				Log.Write("rl-bridge", "PlaceBuilding command missing item_type");
				return null;
			}

			// Find the production queue that has this building ready
			Actor producer = null;
			foreach (var actor in world.ActorsHavingTrait<ProductionQueue>())
			{
				if (actor.Owner != player || actor.IsDead || !actor.IsInWorld)
					continue;

				foreach (var queue in actor.TraitsImplementing<ProductionQueue>())
				{
					foreach (var item in queue.AllQueued())
					{
						if (item.Done && string.Equals(item.Item, cmd.ItemType, StringComparison.OrdinalIgnoreCase))
						{
							producer = actor;
							break;
						}
					}

					if (producer != null) break;
				}

				if (producer != null) break;
			}

			if (producer == null)
			{
				Log.Write("rl-bridge", $"Cannot place '{cmd.ItemType}': no completed building in any production queue");
				return null;
			}

			// Resolve building info for placement validation
			if (!world.Map.Rules.Actors.TryGetValue(cmd.ItemType.ToLowerInvariant(), out var actorInfo))
			{
				Log.Write("rl-bridge", $"Cannot place '{cmd.ItemType}': unknown actor type");
				return null;
			}

			var bi = actorInfo.TraitInfoOrDefault<BuildingInfo>();
			if (bi == null)
			{
				Log.Write("rl-bridge", $"Cannot place '{cmd.ItemType}': not a building");
				return null;
			}

			// Try agent's requested position first
			var requestedCell = new CPos(cmd.TargetX, cmd.TargetY);
			if (cmd.TargetX != 0 || cmd.TargetY != 0)
			{
				if (world.CanPlaceBuilding(requestedCell, actorInfo, bi, null)
					&& bi.IsCloseEnoughToBase(world, player, actorInfo, requestedCell))
				{
					Log.Write("rl-bridge", $"Placing '{cmd.ItemType}' at requested ({cmd.TargetX},{cmd.TargetY})");
					return MakePlaceOrder(cmd.ItemType, requestedCell, producer);
				}
			}

			// Auto-find: search outward from base center
			var baseCenter = GetBaseCenter();
			var foundCell = FindPlacementCell(actorInfo, bi, baseCenter);
			if (foundCell.HasValue)
			{
				Log.Write("rl-bridge", $"Auto-placed '{cmd.ItemType}' at ({foundCell.Value.X},{foundCell.Value.Y}) near base center ({baseCenter.X},{baseCenter.Y})");
				return MakePlaceOrder(cmd.ItemType, foundCell.Value, producer);
			}

			Log.Write("rl-bridge", $"Cannot place '{cmd.ItemType}': no valid cell found near base");
			return null;
		}

		Order MakePlaceOrder(string itemType, CPos cell, Actor producer)
		{
			return new Order("PlaceBuilding", player.PlayerActor,
				Target.FromCell(world, cell), false)
			{
				TargetString = itemType,
				ExtraData = producer.ActorID,
			};
		}

		CPos GetBaseCenter()
		{
			// Use Construction Yard location as base center
			foreach (var actor in world.ActorsHavingTrait<BaseProvider>())
			{
				if (actor.Owner == player && !actor.IsDead && actor.IsInWorld)
					return actor.Location;
			}

			// Fallback: first owned building
			foreach (var actor in world.ActorsHavingTrait<Building>())
			{
				if (actor.Owner == player && !actor.IsDead && actor.IsInWorld)
					return actor.Location;
			}

			return new CPos(world.Map.MapSize.Width / 2, world.Map.MapSize.Height / 2);
		}

		CPos? FindPlacementCell(ActorInfo actorInfo, BuildingInfo bi, CPos center)
		{
			// Search in expanding rings from center, up to 20 cells out
			foreach (var cell in world.Map.FindTilesInAnnulus(center, 0, 20))
			{
				if (!world.CanPlaceBuilding(cell, actorInfo, bi, null))
					continue;

				if (!bi.IsCloseEnoughToBase(world, player, actorInfo, cell))
					continue;

				return cell;
			}

			return null;
		}

		Order CreateCancelProductionOrder(RLProto.Command cmd)
		{
			if (string.IsNullOrEmpty(cmd.ItemType))
			{
				Log.Write("rl-bridge", "CancelProduction command missing item_type");
				return null;
			}

			// Find the production queue producing this item
			foreach (var actor in world.ActorsHavingTrait<ProductionQueue>())
			{
				if (actor.Owner != player || actor.IsDead || !actor.IsInWorld)
					continue;

				foreach (var queue in actor.TraitsImplementing<ProductionQueue>())
				{
					foreach (var item in queue.AllQueued())
					{
						if (string.Equals(item.Item, cmd.ItemType, StringComparison.OrdinalIgnoreCase))
							return Order.CancelProduction(actor, cmd.ItemType, 1);
					}
				}
			}

			Log.Write("rl-bridge", $"Cannot cancel '{cmd.ItemType}': not in any production queue");
			return null;
		}

		Order CreateSetRallyPointOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			var cell = new CPos(cmd.TargetX, cmd.TargetY);
			return new Order("SetRallyPoint", subject, Target.FromCell(world, cell), false);
		}

		Order CreateDisguiseOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			var target = world.GetActorById(cmd.TargetActorId);
			if (!IsTargetable(target))
				return null;

			return new Order("Disguise", subject, Target.FromActor(target), cmd.Queued);
		}

		Order CreateGuardOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			var target = world.GetActorById(cmd.TargetActorId);
			if (!IsTargetable(target))
				return null;

			return new Order("Guard", subject, Target.FromActor(target), cmd.Queued);
		}

		Order CreateSetStanceOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			// Stance encoded in target_x: 0=HoldFire, 1=ReturnFire, 2=Defend, 3=AttackAnything
			return new Order("SetUnitStance", subject, false)
			{
				ExtraData = (uint)Math.Clamp(cmd.TargetX, 0, 3)
			};
		}

		Order CreateEnterTransportOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			var target = world.GetActorById(cmd.TargetActorId);
			if (!IsTargetable(target))
				return null;

			return new Order("EnterTransport", subject, Target.FromActor(target), cmd.Queued);
		}

		Order CreateUnloadOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			return new Order("Unload", subject, false);
		}

		Order CreatePowerDownOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			return new Order("PowerDown", subject, false);
		}

		Order CreateSetPrimaryOrder(RLProto.Command cmd)
		{
			var subject = world.GetActorById(cmd.ActorId);
			if (!IsOwned(subject))
				return null;

			return new Order("PrimaryProducer", subject, false);
		}
	}
}

using FluentValidation;

namespace AssettoServer.Server.Configuration;

public class ACServerConfigurationValidator : AbstractValidator<ACServerConfiguration>
{
    public ACServerConfigurationValidator()
    {
        RuleFor(cfg => cfg.Extra).ChildRules(extra =>
        {
            extra.RuleFor(x => x.ValidateDlcOwnership).NotNull();
            extra.RuleFor(x => x.ServerDescriptionPath).NotNull();
            extra.RuleFor(x => x.RainTrackGripReductionPercent).InclusiveBetween(0, 0.5);
            extra.RuleFor(x => x.EnablePlugins).NotNull();
            extra.RuleFor(x => x.IgnoreConfigurationErrors).NotNull();
            extra.RuleFor(x => x.UserGroups).NotNull();
            extra.RuleFor(x => x.BlacklistUserGroup).NotEmpty();
            extra.RuleFor(x => x.WhitelistUserGroup).NotEmpty();
            extra.RuleFor(x => x.AdminUserGroup).NotEmpty();

            extra.RuleFor(x => x.AiParams).ChildRules(aiParams =>
            {
                aiParams.RuleFor(ai => ai.MinSpawnDistancePoints).LessThanOrEqualTo(ai => ai.MaxSpawnDistancePoints);
                aiParams.RuleFor(ai => ai.MinAiSafetyDistanceMeters).LessThanOrEqualTo(ai => ai.MaxAiSafetyDistanceMeters);
                aiParams.RuleFor(ai => ai.MinSpawnProtectionTimeSeconds).LessThanOrEqualTo(ai => ai.MaxSpawnProtectionTimeSeconds);
                aiParams.RuleFor(ai => ai.MinCollisionStopTimeSeconds).LessThanOrEqualTo(ai => ai.MaxCollisionStopTimeSeconds);
                aiParams.RuleFor(ai => ai.MaxSpeedVariationPercent).InclusiveBetween(0, 1);
                aiParams.RuleFor(ai => ai.DefaultAcceleration).GreaterThan(0);
                aiParams.RuleFor(ai => ai.DefaultDeceleration).GreaterThan(0);
                aiParams.RuleFor(ai => ai.CorneringGForce).InclusiveBetween(0.01f, 1f);
                aiParams.RuleFor(ai => ai.FastLaneCorneringGForce).InclusiveBetween(0.01f, 1f);
                aiParams.RuleFor(ai => ai.CorneringBrakeGForce).InclusiveBetween(0.01f, 1f);
                aiParams.RuleFor(ai => ai.LaneChangeMaxAggression).GreaterThan(0);
                aiParams.RuleFor(ai => ai.LaneChangeMinSpeedRatio).GreaterThan(0).LessThanOrEqualTo(ai => ai.LaneChangeMaxSpeedRatio);
                aiParams.RuleFor(ai => ai.LaneChangeMaxSpeedRatio).GreaterThan(0);
                aiParams.RuleFor(ai => ai.LaneChangeMinDurationScale).GreaterThan(0).LessThanOrEqualTo(ai => ai.LaneChangeMaxDurationScale);
                aiParams.RuleFor(ai => ai.LaneChangeMaxDurationScale).GreaterThan(0);
                aiParams.RuleFor(ai => ai.LaneChangeMinDurationSeconds).GreaterThan(0).LessThanOrEqualTo(ai => ai.LaneChangeMaxDurationSeconds);
                aiParams.RuleFor(ai => ai.LaneChangeMaxDurationSeconds).GreaterThan(0);
                aiParams.RuleFor(ai => ai.LaneChangeMinLengthMeters).GreaterThan(0);
                aiParams.RuleFor(ai => ai.NamePrefix).NotNull();
                aiParams.RuleFor(ai => ai.IgnoreObstaclesAfterSeconds).GreaterThanOrEqualTo(0);
                aiParams.RuleFor(ai => ai.HourlyTrafficDensity)
                    .Must(htd => htd?.Count == 24)
                    .When(ai => ai.HourlyTrafficDensity != null)
                    .WithMessage("HourlyTrafficDensity must have exactly 24 entries");
                aiParams.RuleFor(ai => ai.CarSpecificOverrides).NotNull();
                aiParams.RuleFor(ai => ai.AiBehaviorUpdateIntervalHz).GreaterThan(0);
                aiParams.RuleFor(ai => ai.PlayerObstacleDetectionConeDegrees).InclusiveBetween(1, 90).WithMessage("PlayerObstacleDetectionConeDegrees must be between 1 and 90 degrees");
                aiParams.RuleFor(ai => ai.PlayerObstacleMaxSplineDistanceMeters).GreaterThan(0).WithMessage("PlayerObstacleMaxSplineDistanceMeters must be greater than 0");
                aiParams.RuleFor(ai => ai.PrioritizePlayerTraffic).NotNull();
                aiParams.RuleFor(ai => ai.SameDirectionTrafficProbability).InclusiveBetween(0.0f, 1.0f).WithMessage("SameDirectionTrafficProbability must be between 0.0 and 1.0");
                aiParams.RuleFor(ai => ai.LaneCountSpecificOverrides).NotNull();
                aiParams.RuleForEach(ai => ai.LaneCountSpecificOverrides).ChildRules(overrides =>
                {
                    overrides.RuleFor(o => o.Key).GreaterThan(0);
                    overrides.RuleFor(o => o.Value.MinAiSafetyDistanceMeters).LessThanOrEqualTo(o => o.Value.MaxAiSafetyDistanceMeters);
                });
            });
        });

        RuleFor(cfg => cfg.Server).ChildRules(server =>
        {
            server.RuleFor(s => s.AdminPassword).NotEmpty().MinimumLength(8);
            server.RuleFor(s => s.Track).NotEmpty();
            server.RuleFor(s => s.TrackConfig).NotNull();
            server.RuleFor(s => s.FuelConsumptionRate).GreaterThanOrEqualTo(0);
            server.RuleFor(s => s.MechanicalDamageRate).GreaterThanOrEqualTo(0);
            server.RuleFor(s => s.TyreConsumptionRate).GreaterThanOrEqualTo(0);
            server.RuleFor(s => s.LegalTyres).NotNull();
            server.RuleFor(s => s.WelcomeMessagePath).NotNull();
            server.RuleFor(s => s.TimeOfDayMultiplier).GreaterThanOrEqualTo(0);

            server.RuleForEach(s => s.Weathers).ChildRules(weather =>
            {
                weather.RuleFor(w => w.BaseTemperatureAmbient).GreaterThanOrEqualTo(0);
                weather.RuleFor(w => w.WindBaseSpeedMin).LessThanOrEqualTo(w => w.WindBaseSpeedMax);
            });

            server.RuleFor(s => s.DynamicTrack).NotNull().ChildRules(dynTrack =>
            {
                dynTrack.RuleFor(d => d.BaseGrip).InclusiveBetween(0, 1);
            });
        });

        RuleFor(cfg => cfg.EntryList).ChildRules(entryList =>
        {
            entryList.RuleForEach(el => el.Cars).ChildRules(car =>
            {
                car.RuleFor(c => c.Model).NotNull();
                car.RuleFor(c => c.Guid).NotNull();
            });
        });
    }
}

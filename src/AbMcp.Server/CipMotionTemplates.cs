using System.Globalization;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace AbMcp.Server;

/// <summary>
/// 从 Studio 5000 V37 官方 AOP 导出的 CIP Motion 驱动（Kinetix 5500 2198-H003-ERS，独立母排）与 AXIS_CIP_DRIVE 模板。
/// </summary>
internal static class CipMotionTemplates
{
    const string Kinetix5500CommXml = """
<Communications>
<ConfigData ConfigSize="376">
<Data Format="L5K">
[380,3,257,46,430572775,0,2565904,131588,1,0,0,0,0,0,0,0,0,-1027080192,0,0,0,0,0,0,0,524296000,524296000,524296000
		,524296000,0,0,1,0,0,460,-65536,1045220557,0,0,0,0,1120403456,1120403456,0,1120403456,1124859904,0,0,1120403456
		,1,1,0,0,0,0,0,0,0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,2,0,1,0,8192000,8192125,1034,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]
</Data>
</ConfigData>
<Connections>
<Connection Name="MotionDiagnostics" RPI="1000" Type="DiagnosticInput" EventID="0" ProgrammaticallySendEventTrigger="false">
<InputTag ExternalAccess="Read/Write" OpcUaAccess="None">
<Data Format="Decorated">
<Structure DataType="AB:Motion_Diagnostics:S:1">
<DataValueMember Name="LostControllerToDriveTransmissions" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="LateControllerToDriveTransmissions" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="LostDriveToControllerTransmissions" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="LateDriveToControllerTransmissions" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="LastControllerToDriveTime" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="AverageControllerToDriveTime" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="MaximumControllerToDriveTime" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="LastDriveToControllerTime" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="AverageDriveToControllerTime" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="MaximumDriveToControllerTime" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="LastSystemClockJitter" DataType="DINT" Radix="Decimal" Value="0" />
<DataValueMember Name="AverageSystemClockJitter" DataType="DINT" Radix="Decimal" Value="0" />
<DataValueMember Name="MaximumSystemClockJitter" DataType="DINT" Radix="Decimal" Value="0" />
<DataValueMember Name="TimingStatisticsEnabled" DataType="SINT" Radix="Decimal" Value="0" />
<DataValueMember Name="ControllerToDriveConnectionSize" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="DriveToControllerConnectionSize" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="NominalControllerToDriveTime" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="NominalDriveToControllerTime" DataType="INT" Radix="Decimal" Value="0" />
<DataValueMember Name="CoarseUpdatePeriod" DataType="INT" Radix="Decimal" Value="0" />
</Structure>
</Data>
</InputTag>
</Connection>
<Connection Name="MotionSync" RPI="2000" Type="MotionSync" EventID="0" ProgrammaticallySendEventTrigger="false" />
</Connections>
</Communications>
""";

    const string Kinetix5500ExtXml = """
<ExtendedProperties>
<public><Vendor>Rockwell Automation/Allen-Bradley</Vendor><CatNum>2198-H003-ERS</CatNum><FeedbackDevice1>1</FeedbackDevice1><ConfigID>102</ConfigID></public>
</ExtendedProperties>
""";

    const string AxisCipDriveParamsXml = """
<AxisParameters MotionGroup="MG1" MotionModule="Drive1:Ch1" ApplicationCatalogNumberInstance="0" ApplicationCatalogNumberVersion="0" AxisConfiguration="Position Loop" FeedbackConfiguration="Motor Feedback" MotorDataSource="Nameplate Datasheet" MotorCatalogNumber="&lt;none&gt;" Feedback1Type="Not Specified" MotorType="Not Specified" MotionScalingConfiguration="Control Scaling" ConversionConstant="1000000.0" OutputCamExecutionTargets="0" PositionUnits="Position Units" AverageVelocityTimebase="0.25" PositionUnwind="1000000" HomeMode="Active" HomeDirection="Bi-directional Forward" HomeSequence="Immediate" HomeConfigurationBits="16#0000_0000" HomePosition="0.0" HomeOffset="0.0" HomeSpeed="0.0" HomeReturnSpeed="0.0" MaximumSpeed="0.0" MaximumAcceleration="0.0" MaximumDeceleration="0.0" ProgrammedStopMode="Fast Stop" MasterInputConfigurationBits="1" MasterPositionFilterBandwidth="0.1" VelocityFeedforwardGain="100.0" AccelerationFeedforwardGain="0.0" PositionErrorTolerance="0.0" PositionLockTolerance="0.001" VelocityOffset="0.0" TorqueOffset="0.0" FrictionCompensationWindow="0.0" BacklashReversalOffset="0.0" TuningTravelLimit="0.0" TuningSpeed="0.0" TuningTorque="100.0" DampingFactor="1.0" DriveModelTimeConstant="0.010745819" PositionServoBandwidth="0.92567945" VelocityServoBandwidth="3.7027178" VelocityDroop="0.0" VelocityLimitPositive="0.0" VelocityLimitNegative="0.0" VelocityThreshold="0.0" VelocityStandstillWindow="0.0" TorqueLimitPositive="0.0" TorqueLimitNegative="0.0" TorqueThreshold="0.0" StoppingTorque="0.0" StoppingTimeLimit="1.0" LoadInertiaRatio="0.0" RegistrationInputs="1" MaximumAccelerationJerk="0.0" MaximumDecelerationJerk="0.0" DynamicsConfigurationBits="7" AccelerationLimit="0.0" DecelerationLimit="0.0" PositionIntegratorBandwidth="0.0" PositionErrorToleranceTime="0.0" PositionIntegratorControl="0" VelocityErrorTolerance="0.0" VelocityErrorToleranceTime="0.01" VelocityIntegratorControl="0" VelocityLockTolerance="0.0" SystemInertia="0.0" TorqueLowPassFilterBandwidth="18.513588" TorqueNotchFilterFrequency="0.0" TorqueRateLimit="1000000.0" OvertorqueLimit="200.0" OvertorqueLimitTime="0.0" UndertorqueLimit="10.0" UndertorqueLimitTime="0.0" FluxCurrentReference="0.0" CurrentError="0.0" TorqueLoopBandwidth="0.0" StoppingAction="Current Decel Disable" MechanicalBrakeControl="Automatic" MechanicalBrakeReleaseDelay="0.0" MechanicalBrakeEngageDelay="0.0" InverterCapacity="0.0" ConverterCapacity="0.0" InverterOverloadAction="None" MotorOverloadAction="None" CIPAxisExceptionAction="Unsupported Unsupported Unsupported Disable Disable Disable Unsupported Disable Disable Disable Disable Disable Unsupported Disable Disable Disable Disable Unsupported Disable Unsupported Disable Disable Unsupported Disable Unsupported Disable Unsupported Unsupported Unsupported Disable Disable Disable Unsupported Disable Disable Disable Unsupported Unsupported Unsupported Disable Disable Unsupported Unsupported Unsupported Unsupported Disable Unsupported Disable Unsupported Disable Disable Disable Unsupported Unsupported Disable Disable Disable Disable Unsupported Unsupported Unsupported Unsupported Disable Unsupported" CIPAxisExceptionActionRA="Unsupported Unsupported Disable Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Disable Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Disable Disable Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported" MotorOverspeedUserLimit="120.0" MotorThermalOverloadUserLimit="110.0" InverterThermalOverloadUserLimit="110.0" PositionLeadLagFilterBandwidth="0.0" PositionLeadLagFilterGain="0.0" VelocityNegativeFeedforwardGain="0.0" BacklashCompensationWindow="0.0" TorqueLeadLagFilterBandwidth="0.0" TorqueLeadLagFilterGain="1.0" MotorUnit="Rev" Feedback1Unit="Rev" ScalingSource="From Calculator" LoadType="Direct Coupled Rotary" ActuatorType="&lt;none&gt;" TravelMode="Unlimited" PositionScalingNumerator="1.0" PositionScalingDenominator="1.0" PositionUnwindNumerator="1.0" PositionUnwindDenominator="1.0" TravelRange="1000.0" MotionResolution="1000000" MotionPolarity="Normal" MotorTestResistance="0.0" MotorTestInductance="0.0" TuneFriction="0.0" TuneLoadOffset="0.0" TuningSelect="Total Inertia" TuningDirection="Uni-directional Forward" ApplicationType="Basic" LoopResponse="Medium" FrictionCompensationSliding="0.0" FrictionCompensationStatic="0.0" FrictionCompensationViscous="0.0" PositionLoopBandwidth="0.92567945" VelocityLoopBandwidth="3.7027178" VelocityIntegratorBandwidth="0.0" FeedbackDataLossUserLimit="4" MotionExceptionAction="Unsupported Disable Disable Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported Unsupported" SoftTravelLimitChecking="false" LoadRatio="0.0" TuneInertiaMass="0.0" SoftTravelLimitPositive="0.0" SoftTravelLimitNegative="0.0" GainTuningConfigurationBits="16#0141" SystemBandwidth="0.0" VelocityLowPassFilterBandwidth="0.0" TransmissionRatioInput="1" TransmissionRatioOutput="1" ActuatorLead="1.0" ActuatorLeadUnit="Millimeter/Rev" ActuatorDiameter="1.0" ActuatorDiameterUnit="Millimeter" SystemAccelerationBase="0.0" DriveModelTimeConstantBase="0.000505819" DriveRatedPeakCurrent="2.5" HookupTestDistance="1.0" HookupTestFeedbackChannel="Feedback 1" LoadCoupling="Rigid" SystemDamping="1.0" CurrentVectorLimit="0.0" LoadObserverConfiguration="Disabled" LoadObserverBandwidth="0.0" LoadObserverIntegratorBandwidth="0.0" LoadObserverFeedbackGain="0.5" AxisID="1521428109" InterpolatedPositionConfiguration="16#0000_0002" AxisUpdateSchedule="Base" ProvingConfiguration="Disabled" TorqueProveCurrent="0.0" BrakeTestTorque="0.0" BrakeSlipTolerance="0.0" ZeroSpeed="1.0" ZeroSpeedTime="0.0" AdaptiveTuningConfiguration="Disabled" TorqueNotchFilterHighFrequencyLimit="4000.0" TorqueNotchFilterLowFrequencyLimit="14.810871" TorqueNotchFilterTuningThreshold="5.0" CoastingTimeLimit="0.0" BusOvervoltageOperationalLimit="730.0" CurrentLoopBandwidthScalingFactor="0.0" CurrentLoopBandwidth="1000.0" DriveRatedVoltage="460.0" MaxOutputFrequency="600.0" MotorTestDataValid="False" HookupTestSpeed="0.0" TestModeConfiguration="Controller Loop Back" TestModeEnable="Disabled" />
""";

    public static bool IsKinetix5500(string catalogNumber) =>
        catalogNumber.Equals("2198-H003-ERS", StringComparison.OrdinalIgnoreCase);

    public static XElement BuildKinetix5500Communications() => XElement.Parse(Kinetix5500CommXml);

    public static XElement BuildKinetix5500ExtendedProperties(string catalogNumber)
    {
        var el = XElement.Parse(Kinetix5500ExtXml);
        var cat = el.Element("public")?.Element("CatNum");
        if (cat is not null) cat.Value = catalogNumber;
        return el;
    }

    public static XElement BuildAxisCipDriveParameters(
        string motionGroup,
        string driveModule,
        int channel,
        double conversionConstant,
        string positionUnits,
        double maximumSpeed,
        double maximumAcceleration,
        double maximumDeceleration)
    {
        var el = XElement.Parse(AxisCipDriveParamsXml);
        el.SetAttributeValue("MotionGroup", motionGroup);
        el.SetAttributeValue("MotionModule", $"{driveModule}:Ch{channel}");
        el.SetAttributeValue("AxisID", RandomNumberGenerator.GetInt32(100_000_000, int.MaxValue).ToString(CultureInfo.InvariantCulture));
        el.SetAttributeValue("PositionUnits", positionUnits);
        el.SetAttributeValue("ConversionConstant", conversionConstant.ToString("0.0#####", CultureInfo.InvariantCulture));
        el.SetAttributeValue("PositionUnwind", Math.Round(conversionConstant).ToString("0", CultureInfo.InvariantCulture));
        el.SetAttributeValue("MaximumSpeed", maximumSpeed.ToString("0.0#####", CultureInfo.InvariantCulture));
        el.SetAttributeValue("MaximumAcceleration", maximumAcceleration.ToString("0.0#####", CultureInfo.InvariantCulture));
        el.SetAttributeValue("MaximumDeceleration", maximumDeceleration.ToString("0.0#####", CultureInfo.InvariantCulture));
        return el;
    }
}

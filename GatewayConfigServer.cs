using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using IBizLibrary;

namespace kat_pcgw_nexus
{
    /// <summary>
    /// Nexus-1 (Launcher 2.1.8-compatible) GatewayComm UDP config handler.
    /// Listens on UDP 29271 for 84 11 67 (selected device), 84 11 66 (chunked zlib JSON),
    /// and 84 11 65 (package config request), syncing driver settings into Windows KAT Gateway
    /// shared memory and replying 84 11 02 + 84 11 03 to clientIP:19271.
    /// </summary>
    internal sealed class GatewayConfigServer
    {
        public const int LocalListenPort = 29271;
        public const int RemoteReplyPort = 19271;

        private const byte Magic0 = 0x84;
        private const byte Magic1 = 0x11;

        private const byte CmdReplySelectedSn = 0x02;
        private const byte CmdReplyPackageConfig = 0x03;
        private const byte CmdRequestPackageConfig = 0x65; // 'e'
        private const byte CmdUploadConfigChunk = 0x66;    // 'f'
        private const byte CmdSetSelectedDevice = 0x67;    // 'g'

        private const int MaxConfigBytes = 4 * 1024 * 1024; // 0x400000
        private const int UploadChunkSize = 1000;
        private const int ReplyConfigPayloadMax = 1000;
        private const int ReplyConfigPacketSize = 1007; // 0x3ef (3B header + 4B len + 1000B payload)
        private const int ReplySnPacketSize = 19;       // 0x13  (3B header + 16B SN)

        private const string GatewayMobilePackage = "com.kat.GatewayMobile";

        private sealed class ClientConfigState
        {
            public readonly object SyncRoot = new();
            public string LastSelectedSn = "";
            public string LastSelectedDeviceShortName = "";
            public string GameLocalConfigJson = "";

            // Active 0x66 chunk reassembly buffer
            public int ActiveSeq = int.MinValue;
            public int ActiveTotalSize;
            public byte ActiveTotalParts;
            public byte[]? ActiveBuffer;
            public bool[]? ReceivedParts;
            public int ReceivedPartCount;
        }

        private readonly Func<string> _getActiveTreadmillSn;
        private readonly ConcurrentDictionary<IPAddress, ClientConfigState> _clients = new();
        private UdpClient? _udpClient;

        public GatewayConfigServer(Func<string> getActiveTreadmillSn)
        {
            _getActiveTreadmillSn = getActiveTreadmillSn;
        }

        public void Start(IPAddress netInterface)
        {
            if (_udpClient != null)
                return;

            _udpClient = new UdpClient(new IPEndPoint(netInterface, LocalListenPort));
            _udpClient.BeginReceive(OnPacketReceived, null);
        }

        public void Stop()
        {
            _udpClient?.Close();
            _udpClient = null;
            _clients.Clear();
        }

        private void OnPacketReceived(IAsyncResult ar)
        {
            try
            {
                var udp = _udpClient;
                if (udp == null)
                    return;

                IPEndPoint? remoteEndPoint = new IPEndPoint(IPAddress.Any, 0);
                byte[] data = udp.EndReceive(ar, ref remoteEndPoint);
                udp.BeginReceive(OnPacketReceived, null);

                if (remoteEndPoint == null)
                    return;

                HandlePacket(data, remoteEndPoint);
            }
            catch (ObjectDisposedException)
            {
                // Stopped
            }
            catch (SocketException)
            {
                // Transient socket error
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GatewayConfigServer receive error: {ex.Message}");
            }
        }

        private void HandlePacket(byte[] data, IPEndPoint remoteEndPoint)
        {
            if (data.Length < 3 || data[0] != Magic0 || data[1] != Magic1)
                return;

            var state = _clients.GetOrAdd(remoteEndPoint.Address, _ => new ClientConfigState());

            switch (data[2])
            {
                case CmdSetSelectedDevice:
                    HandleSetSelectedDevice(state, data);
                    break;
                case CmdUploadConfigChunk:
                    HandleUploadConfigChunk(state, data);
                    break;
                case CmdRequestPackageConfig:
                    HandleRequestPackageConfig(state, data, remoteEndPoint.Address);
                    break;
            }
        }

        private static void HandleSetSelectedDevice(ClientConfigState state, byte[] data)
        {
            // Layout (min 290B = 0x122):
            // [0..1] = 84 11, [2] = 0x67, [3..18] = sn[16], [19..34] = shortName[16], [35..289] = hostPackage[255]
            if (data.Length < 290)
                return;

            string sn = ReadAsciiZ(data, 3, 16);
            string shortName = ReadAsciiZ(data, 19, 16);
            string hostPackage = ReadAsciiZ(data, 35, 255);

            if (!string.Equals(hostPackage, GatewayMobilePackage, StringComparison.Ordinal))
                return;

            lock (state.SyncRoot)
            {
                state.LastSelectedSn = sn;
                state.LastSelectedDeviceShortName = shortName;
            }

            Debug.WriteLine($"GatewayConfigServer: SetSelectedDevice sn={sn} shortName={shortName}");
        }

        private static void HandleUploadConfigChunk(ClientConfigState state, byte[] data)
        {
            // Layout (min 1013B = 0x3f5):
            // [0..1] = 84 11, [2] = 0x66, [3..6] = totalSize:i32, [7..10] = seq:i32,
            // [11] = partIdx:u8, [12] = totalParts:u8, [13..1012] = zlibChunk[1000]
            if (data.Length < 1013)
                return;

            int totalSize = BitConverter.ToInt32(data, 3);
            int seq = BitConverter.ToInt32(data, 7);
            byte partIdx = data[11];
            byte totalParts = data[12];

            if (totalSize <= 0 || totalSize > MaxConfigBytes || totalParts == 0 || partIdx >= totalParts)
                return;

            byte[]? completedCompressed = null;

            lock (state.SyncRoot)
            {
                if (seq != state.ActiveSeq)
                {
                    state.ActiveSeq = seq;
                    state.ActiveTotalSize = totalSize;
                    state.ActiveTotalParts = totalParts;
                    state.ActiveBuffer = new byte[totalSize];
                    state.ReceivedParts = new bool[totalParts];
                    state.ReceivedPartCount = 0;
                }
                else if (totalSize != state.ActiveTotalSize || totalParts != state.ActiveTotalParts || state.ActiveBuffer == null || state.ReceivedParts == null)
                {
                    return;
                }

                int destOffset = partIdx * UploadChunkSize;
                if (destOffset >= state.ActiveTotalSize)
                    return;

                int copyLen = Math.Min(UploadChunkSize, state.ActiveTotalSize - destOffset);
                if (copyLen <= 0 || 13 + copyLen > data.Length)
                    return;

                Buffer.BlockCopy(data, 13, state.ActiveBuffer, destOffset, copyLen);

                if (!state.ReceivedParts[partIdx])
                {
                    state.ReceivedParts[partIdx] = true;
                    state.ReceivedPartCount++;
                }

                if (state.ReceivedPartCount == state.ActiveTotalParts)
                {
                    completedCompressed = state.ActiveBuffer;
                    state.ActiveBuffer = null;
                    state.ReceivedParts = null;
                    state.ReceivedPartCount = 0;
                }
            }

            if (completedCompressed == null)
                return;

            try
            {
                string decompressed = ZlibDecompressToUtf8(completedCompressed);
                lock (state.SyncRoot)
                {
                    state.GameLocalConfigJson = decompressed;
                }
                Debug.WriteLine($"GatewayConfigServer: Received gameLocalConfig ({decompressed.Length} chars)");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GatewayConfigServer: Zlib decompress failed: {ex.Message}");
            }
        }

        private void HandleRequestPackageConfig(ClientConfigState state, byte[] data, IPAddress clientIp)
        {
            // Layout (min 259B = 0x103):
            // [0..1] = 84 11, [2] = 0x65, [3..258] = packageName[256]
            if (data.Length < 259)
                return;

            string packageName = ReadUtf8Z(data, 3, 256);

            string sn;
            string shortName;
            string localConfigJson;
            lock (state.SyncRoot)
            {
                sn = state.LastSelectedSn;
                shortName = state.LastSelectedDeviceShortName;
                localConfigJson = state.GameLocalConfigJson;
            }

            if (string.IsNullOrEmpty(sn))
                sn = _getActiveTreadmillSn();

            // 1. Reply 84 11 02 <sn> (19 bytes) to clientIP:19271
            SendSelectedSnReply(clientIp, sn);

            if (string.IsNullOrWhiteSpace(localConfigJson))
                return;

            // 2. Extract matching package entry (or "Default") using case-insensitive lookups
            if (!TryExtractPackageConfig(localConfigJson, packageName, out string packageJson))
                return;

            // 3. Apply driver/vehicle/input/back settings to Windows KAT Gateway shared memory
            ApplyConfigToGateway(packageJson, shortName);

            // 4. Compress package entry JSON and reply 84 11 03 (1007 bytes) to clientIP:19271
            SendPackageConfigReply(clientIp, packageJson);
        }

        private void SendSelectedSnReply(IPAddress clientIp, string sn)
        {
            byte[] packet = new byte[ReplySnPacketSize];
            packet[0] = Magic0;
            packet[1] = Magic1;
            packet[2] = CmdReplySelectedSn;

            if (!string.IsNullOrEmpty(sn))
            {
                byte[] snBytes = Encoding.ASCII.GetBytes(sn);
                int copyLen = Math.Min(snBytes.Length, 16);
                Buffer.BlockCopy(snBytes, 0, packet, 3, copyLen);
            }

            SendReply(clientIp, packet);
        }

        private void SendPackageConfigReply(IPAddress clientIp, string packageJson)
        {
            byte[] compressed;
            try
            {
                compressed = ZlibCompressUtf8(packageJson, CompressionLevel.Optimal);
                if (compressed.Length > ReplyConfigPayloadMax)
                {
                    compressed = ZlibCompressUtf8(packageJson, CompressionLevel.SmallestSize);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GatewayConfigServer: Zlib compress failed: {ex.Message}");
                return;
            }

            byte[] packet = new byte[ReplyConfigPacketSize];
            packet[0] = Magic0;
            packet[1] = Magic1;
            packet[2] = CmdReplyPackageConfig;
            BitConverter.GetBytes(compressed.Length).CopyTo(packet, 3);

            int copyLen = Math.Min(compressed.Length, ReplyConfigPayloadMax);
            Buffer.BlockCopy(compressed, 0, packet, 7, copyLen);

            SendReply(clientIp, packet);
        }

        private void SendReply(IPAddress clientIp, byte[] packet)
        {
            try
            {
                _udpClient?.Send(packet, packet.Length, new IPEndPoint(clientIp, RemoteReplyPort));
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException ex)
            {
                Debug.WriteLine($"GatewayConfigServer send error to {clientIp}:{RemoteReplyPort}: {ex.Message}");
            }
        }

        private static bool TryExtractPackageConfig(string rawConfig, string packageName, out string packageJson)
        {
            packageJson = "";

            string jsonText = rawConfig.Trim();
            if (!jsonText.StartsWith("{", StringComparison.Ordinal) && !jsonText.StartsWith("[", StringComparison.Ordinal))
            {
                try
                {
                    jsonText = Uri.UnescapeDataString(jsonText);
                }
                catch
                {
                    return false;
                }
            }

            try
            {
                using var doc = JsonDocument.Parse(jsonText);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return false;

                if (!TryGetPropertyIgnoreCase(doc.RootElement, "data", out var dataElement) ||
                    dataElement.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }

                JsonElement? defaultMatch = null;
                JsonElement? caseInsensitiveMatch = null;

                foreach (var entry in dataElement.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                        continue;

                    if (!TryGetPropertyIgnoreCase(entry, "packageName", out var pkgProp) ||
                        pkgProp.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    string? entryPkg = pkgProp.GetString();
                    if (string.IsNullOrEmpty(entryPkg))
                        continue;

                    if (string.Equals(entryPkg, packageName, StringComparison.Ordinal))
                    {
                        packageJson = MinifyElement(entry);
                        return true;
                    }

                    if (caseInsensitiveMatch == null && string.Equals(entryPkg, packageName, StringComparison.OrdinalIgnoreCase))
                    {
                        caseInsensitiveMatch = entry;
                    }

                    if (string.Equals(entryPkg, "Default", StringComparison.OrdinalIgnoreCase))
                    {
                        defaultMatch = entry;
                    }
                }

                var chosen = caseInsensitiveMatch ?? defaultMatch;
                if (chosen.HasValue)
                {
                    packageJson = MinifyElement(chosen.Value);
                    return true;
                }

                return false;
            }
            catch (JsonException ex)
            {
                Debug.WriteLine($"GatewayConfigServer: JSON parse error: {ex.Message}");
                return false;
            }
        }

        private static string MinifyElement(JsonElement element)
        {
            return JsonSerializer.Serialize(element);
        }

        private void ApplyConfigToGateway(string packageJson, string deviceShortName)
        {
            try
            {
                if (KATSDKInterfaceHelper.KAT_DRIVER_CONFIG_SN == null &&
                    !string.IsNullOrEmpty(KATSDKInterfaceHelper.objKATModels.serialNumber))
                {
                    KATSDKInterfaceHelper.InitKATSharedMemory();
                }

                using var doc = JsonDocument.Parse(packageJson);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return;

                string effectiveDevice = NormalizeDeviceShortName(deviceShortName);
                bool isC3 = string.Equals(effectiveDevice, "c3", StringComparison.OrdinalIgnoreCase);
                bool isC2 = string.Equals(effectiveDevice, "c2", StringComparison.OrdinalIgnoreCase);

                // 1. Update KAT_DRIVER_CONFIG_<sn> (read-modify-write via IBizLibrary)
                if (KATSDKInterfaceHelper.KAT_DRIVER_CONFIG_SN != null)
                {
                    var cfg = KATSDKInterfaceHelper.KAT_DRIVER_CONFIG_SN.Read();

                    if (isC3)
                    {
                        if (TryGetPropertyIgnoreCase(root, "c3controllerSetting", out var c3) &&
                            c3.ValueKind == JsonValueKind.Object)
                        {
                            if (TryGetFloatIgnoreCase(c3, "walkingSpeed", out float speed))
                                cfg.KATTreadMillConfig.speedMul = speed;
                            if (TryGetIntIgnoreCase(c3, "walkingAccuracy", out int accuracy))
                                cfg.KATTreadMillConfig.ForwardMovementSensitivity = accuracy;
                            if (TryGetBoolIgnoreCase(c3, "cruiseMode", out bool cruise))
                                cfg.KATTreadMillConfig.CruiseMode = cruise;

                            ApplyVehicleConfig(root, c3);
                        }
                        else if (TryGetPropertyIgnoreCase(root, "c2controllerSetting", out var c2Fallback) &&
                                 c2Fallback.ValueKind == JsonValueKind.Object)
                        {
                            if (TryGetFloatIgnoreCase(c2Fallback, "walkingSpeed", out float speed))
                                cfg.KATTreadMillConfig.speedMul = speed;
                            if (TryGetIntIgnoreCase(c2Fallback, "walkingAccuracy", out int accuracy))
                                cfg.KATTreadMillConfig.ForwardMovementSensitivity = accuracy;
                            if (TryGetBoolIgnoreCase(c2Fallback, "cruiseMode", out bool cruise))
                                cfg.KATTreadMillConfig.CruiseMode = cruise;
                        }

                        cfg.KATTreadMillConfig.LateralMovement = false;
                        cfg.KATTreadMillConfig.LateralMovementSensitivity = 0;
                        cfg.KATTreadMillConfig.BackwardMovement = false;
                        cfg.KATTreadMillConfig.BackwardMovementSensitivity = 0;
                        cfg.KATTreadMillConfig.CruiseModeSensitivity = 0;
                    }
                    else if (isC2)
                    {
                        if (TryGetPropertyIgnoreCase(root, "c2controllerSetting", out var c2) &&
                            c2.ValueKind == JsonValueKind.Object)
                        {
                            if (TryGetFloatIgnoreCase(c2, "walkingSpeed", out float speed))
                                cfg.KATTreadMillConfig.speedMul = speed;
                            if (TryGetIntIgnoreCase(c2, "walkingAccuracy", out int accuracy))
                                cfg.KATTreadMillConfig.ForwardMovementSensitivity = accuracy;
                            if (TryGetBoolIgnoreCase(c2, "cruiseMode", out bool cruise))
                                cfg.KATTreadMillConfig.CruiseMode = cruise;
                        }

                        cfg.KATTreadMillConfig.LateralMovement = false;
                        cfg.KATTreadMillConfig.LateralMovementSensitivity = 0;
                        cfg.KATTreadMillConfig.BackwardMovement = false;
                        cfg.KATTreadMillConfig.BackwardMovementSensitivity = 0;
                        cfg.KATTreadMillConfig.CruiseModeSensitivity = 0;
                    }
                    else
                    {
                        // Walk C ("c"), Loco S ("locos"), Mecha ("mecha"), etc.
                        if (TryGetPropertyIgnoreCase(root, "otherControllerSetting", out var other) &&
                            other.ValueKind == JsonValueKind.Object)
                        {
                            if (TryGetFloatIgnoreCase(other, "mappingSpeed", out float speed))
                                cfg.KATTreadMillConfig.speedMul = speed;
                            if (TryGetIntIgnoreCase(other, "walkingTriggerSensitivity", out int fwdSens))
                                cfg.KATTreadMillConfig.ForwardMovementSensitivity = fwdSens;

                            if (TryGetPropertyIgnoreCase(other, "cruiseMovementOptions", out var cruiseOpt) &&
                                cruiseOpt.ValueKind == JsonValueKind.Object)
                            {
                                if (TryGetBoolIgnoreCase(cruiseOpt, "cruiseMovement", out bool cruise))
                                    cfg.KATTreadMillConfig.CruiseMode = cruise;
                                if (TryGetIntIgnoreCase(cruiseOpt, "cruiseTriggerSensitivity", out int cruiseSens))
                                    cfg.KATTreadMillConfig.CruiseModeSensitivity = cruiseSens;
                            }

                            if (TryGetPropertyIgnoreCase(other, "backwardMovementOptions", out var backOpt) &&
                                backOpt.ValueKind == JsonValueKind.Object)
                            {
                                if (TryGetBoolIgnoreCase(backOpt, "backwardMovement", out bool back))
                                    cfg.KATTreadMillConfig.BackwardMovement = back;
                                if (TryGetIntIgnoreCase(backOpt, "backwardTriggerSensitivity", out int backSens))
                                    cfg.KATTreadMillConfig.BackwardMovementSensitivity = backSens;
                            }

                            if (TryGetPropertyIgnoreCase(other, "lateralOptions", out var latOpt) &&
                                latOpt.ValueKind == JsonValueKind.Object)
                            {
                                if (TryGetBoolIgnoreCase(latOpt, "lateralMovement", out bool lat))
                                    cfg.KATTreadMillConfig.LateralMovement = lat;
                                if (TryGetIntIgnoreCase(latOpt, "lateralTriggerSensitivity", out int latSens))
                                    cfg.KATTreadMillConfig.LateralMovementSensitivity = latSens;
                            }
                        }
                    }

                    KATSDKInterfaceHelper.KAT_DRIVER_CONFIG_SN.Write(cfg);
                }

                // 2. Update KAT_INPUT_CONFIG_<sn> (sensorSensitivity)
                if (KATSDKInterfaceHelper.KAT_INPUT_CONFIG != null &&
                    TryGetPropertyIgnoreCase(root, "KAT_INPUT", out var katInput) &&
                    katInput.ValueKind == JsonValueKind.Object &&
                    TryGetFloatIgnoreCase(katInput, "sensorSensitivity", out float sensorSens))
                {
                    var inputCfg = KATSDKInterfaceHelper.KAT_INPUT_CONFIG.Read();
                    inputCfg.sensorSensivity = sensorSens;
                    KATSDKInterfaceHelper.KAT_INPUT_CONFIG.Write(inputCfg);
                }

                // 3. Update KAT_Back_CONFIG_<sn> if present (Gateway 3.0.2+ via reflection)
                ApplyBackConfigIfAvailable(root);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GatewayConfigServer: ApplyConfigToGateway failed: {ex.Message}");
            }
        }

        private static void ApplyVehicleConfig(JsonElement root, JsonElement c3)
        {
            if (KATSDKInterfaceHelper.KAT_Vehicle == null)
                return;

            var vh = KATSDKInterfaceHelper.KAT_Vehicle.Read();

            if (TryGetBoolIgnoreCase(c3, "sittingWalk", out bool sitWalk))
                vh.sitWalking = sitWalk;
            if (TryGetFloatIgnoreCase(c3, "sitWalkingSpeed", out float sitSpeed))
                vh.sitWalkingSpeed = sitSpeed;

            if (TryGetBoolIgnoreCase(c3, "vehicleHub", out bool vehicleHub))
            {
                vh.vehicleHub = vehicleHub;
            }
            else if (TryGetPropertyIgnoreCase(root, "sittingSetting", out var sitting) &&
                     sitting.ValueKind == JsonValueKind.Object &&
                     TryGetBoolIgnoreCase(sitting, "vehicleHub", out bool sittingVehicleHub))
            {
                vh.vehicleHub = sittingVehicleHub;
            }

            if (TryGetBoolIgnoreCase(c3, "quickDriveMode", out bool quickDrive))
            {
                vh.quickDriveMode = quickDrive;
            }
            else if (TryGetPropertyIgnoreCase(root, "sittingSetting", out var sitting2) &&
                     sitting2.ValueKind == JsonValueKind.Object &&
                     TryGetBoolIgnoreCase(sitting2, "quickDriveMode", out bool sittingQuickDrive))
            {
                vh.quickDriveMode = sittingQuickDrive;
            }

            if (TryGetFloatIgnoreCase(c3, "vehicleSpeed", out float vehicleSpeed))
                vh.vehicleHubSpeed = vehicleSpeed;

            KATSDKInterfaceHelper.KAT_Vehicle.Write(vh);
        }

        private static void ApplyBackConfigIfAvailable(JsonElement root)
        {
            bool hasBackSpeed = TryGetFloatIgnoreCase(root, "mecha_back_speed", out float backSpeed);
            bool hasRotAngle = TryGetFloatIgnoreCase(root, "mecha_rotate_angle_limit", out float rotAngle);
            bool hasRotTime = TryGetFloatIgnoreCase(root, "mecha_rotate_time_limit", out float rotTime);
            bool hasAngleAcc = TryGetFloatIgnoreCase(root, "mecha_angle_acceleration", out float angleAcc);
            bool hasMinAcc = TryGetFloatIgnoreCase(root, "mecha_acceleration_threhold", out float minAcc);

            if (!hasBackSpeed && !hasRotAngle && !hasRotTime && !hasAngleAcc && !hasMinAcc)
                return;

            var backField = typeof(KATSDKInterfaceHelper).GetField("KAT_Back_CONFIG", BindingFlags.Public | BindingFlags.Static);
            var backSm = backField?.GetValue(null);
            if (backSm == null)
                return;

            var smType = backSm.GetType();
            var readMethod = smType.GetMethod("Read", Type.EmptyTypes);
            var writeMethod = smType.GetMethod("Write");
            if (readMethod == null || writeMethod == null)
                return;

            object? boxed = readMethod.Invoke(backSm, null);
            if (boxed == null)
                return;

            var backType = boxed.GetType();
            SetStructField(backType, boxed, "BackDelayTime", 100.0f);
            if (hasMinAcc) SetStructField(backType, boxed, "MinAccelerate", minAcc);
            if (hasRotAngle) SetStructField(backType, boxed, "RotateAngle", rotAngle);
            if (hasRotTime) SetStructField(backType, boxed, "RotateTime", rotTime);
            if (hasAngleAcc) SetStructField(backType, boxed, "AngleAcceleration", angleAcc);
            if (hasBackSpeed) SetStructField(backType, boxed, "BackSpeed", backSpeed);

            writeMethod.Invoke(backSm, new[] { boxed });
        }

        private static void SetStructField(Type structType, object boxedStruct, string fieldName, object value)
        {
            structType.GetField(fieldName, BindingFlags.Public | BindingFlags.Instance)?.SetValue(boxedStruct, value);
        }

        private static string NormalizeDeviceShortName(string shortName)
        {
            if (!string.IsNullOrWhiteSpace(shortName))
                return shortName.Trim();

            string devName = ComUtility.KATDevice.ToString();
            if (devName.StartsWith("walk_c3", StringComparison.OrdinalIgnoreCase))
                return "c3";
            if (devName.StartsWith("walk_c2", StringComparison.OrdinalIgnoreCase))
                return "c2";
            if (string.Equals(devName, "walk_c", StringComparison.OrdinalIgnoreCase))
                return "c";
            if (devName.StartsWith("loco", StringComparison.OrdinalIgnoreCase))
                return "locos";
            return "";
        }

        private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
        {
            if (obj.ValueKind == JsonValueKind.Object)
            {
                if (obj.TryGetProperty(name, out value))
                    return true;

                foreach (var prop in obj.EnumerateObject())
                {
                    if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = prop.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        private static bool TryGetFloatIgnoreCase(JsonElement obj, string name, out float value)
        {
            value = 0f;
            if (!TryGetPropertyIgnoreCase(obj, name, out var prop))
                return false;

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetSingle(out value))
                return true;

            if (prop.ValueKind == JsonValueKind.String &&
                float.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }

            return false;
        }

        private static bool TryGetIntIgnoreCase(JsonElement obj, string name, out int value)
        {
            value = 0;
            if (!TryGetPropertyIgnoreCase(obj, name, out var prop))
                return false;

            if (prop.ValueKind == JsonValueKind.Number)
            {
                if (prop.TryGetInt32(out value))
                    return true;
                if (prop.TryGetDouble(out double d))
                {
                    value = (int)d;
                    return true;
                }
            }

            if (prop.ValueKind == JsonValueKind.String &&
                int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }

            return false;
        }

        private static bool TryGetBoolIgnoreCase(JsonElement obj, string name, out bool value)
        {
            value = false;
            if (!TryGetPropertyIgnoreCase(obj, name, out var prop))
                return false;

            if (prop.ValueKind == JsonValueKind.True)
            {
                value = true;
                return true;
            }

            if (prop.ValueKind == JsonValueKind.False)
            {
                value = false;
                return true;
            }

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int i))
            {
                value = i != 0;
                return true;
            }

            if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out value))
                return true;

            return false;
        }

        private static string ReadAsciiZ(byte[] data, int offset, int maxLen)
        {
            int limit = Math.Min(data.Length - offset, maxLen);
            if (limit <= 0)
                return "";

            int len = 0;
            while (len < limit && data[offset + len] != 0)
                len++;

            return Encoding.ASCII.GetString(data, offset, len);
        }

        private static string ReadUtf8Z(byte[] data, int offset, int maxLen)
        {
            int limit = Math.Min(data.Length - offset, maxLen);
            if (limit <= 0)
                return "";

            int len = 0;
            while (len < limit && data[offset + len] != 0)
                len++;

            return Encoding.UTF8.GetString(data, offset, len);
        }

        private static string ZlibDecompressToUtf8(byte[] compressed)
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return Encoding.UTF8.GetString(output.ToArray());
        }

        private static byte[] ZlibCompressUtf8(string text, CompressionLevel level)
        {
            byte[] raw = Encoding.UTF8.GetBytes(text);
            using var output = new MemoryStream();
            using (var zlib = new ZLibStream(output, level, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }
            return output.ToArray();
        }
    }
}

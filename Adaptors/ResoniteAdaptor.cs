using ResoniteLink;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.WebSockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace CalibrationEnv
{
    internal class ResoniteTemplateObject
    {
        public string tag = "";
        public string name = "";
        public string slotJsonString = "";

        // Key / Value: variableName / componentId
        public Dictionary<string, string> variableMap = new Dictionary<string, string>();

        public ResoniteTemplateObject(string tag, string slotJsonString)
        {
            this.tag = tag;
            this.slotJsonString = slotJsonString;
        }
    }

    internal class ResoniteSpawnedObject
    {
        public string worldModelId = "";
        public string resoniteId = "";

        public ResoniteSpawnedObject(string worldModelId, string resoniteId)
        {
            this.worldModelId = worldModelId;
            this.resoniteId = resoniteId;
        }
    }

    internal class ResoniteAdaptor(WorldModel worldModel) : Adaptor(worldModel, 33) // NOTE: send rate for ResoniteAdaptor fixed in build
    {
        // receive - used for ResoniteLink connection to receive data from Resonite world
        private ClientWebSocket? receiveSocket;
        private readonly SemaphoreSlim receiveSocketLock = new(1, 1);
        [MemberNotNullWhen(true, nameof(receiveSocket))]
        private bool IsReceiveReady => receiveSocket != null && receiveSocket.State == WebSocketState.Open;
        private bool disconnectReceivePrinted = false;

        // We use this to track if we've received existing Templates from Resonite or not, set to false to re-trigger this at runtime
        private bool templatesParsed = false;
        private ConcurrentDictionary<string, ResoniteTemplateObject> templateMap = new ConcurrentDictionary<string, ResoniteTemplateObject>();
        private ConcurrentDictionary<string, ResoniteSpawnedObject> spawnedTemplates = new ConcurrentDictionary<string, ResoniteSpawnedObject>();

        // send - used for Resonite connection to send data to Resonite world
        private readonly int resonitePort = 5001;
        private HttpListener? sendServer;
        private WebSocket? sendSocket;
        private readonly SemaphoreSlim sendSocketLock = new(1, 1);
        [MemberNotNullWhen(true, nameof(sendSocket))]
        protected override bool IsSendReady => sendSocket != null && sendSocket.State == WebSocketState.Open;
        private bool disconnectSendPrinted = false;

        // interval times for requesting slots from Resonite world, in ms
        protected readonly int RequestRootIntervalMs = 1000;
        protected readonly int RequestChildIntervalMs = 33;

        private const int MAX_MESSAGE_SIZE = 1024 * 1024 * 2; // 2 MB
        private const int BUFFER_SIZE = 8192 * 2;

        // pending requests collection,
        // to match responses with requests using message ID
        private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> pendingRequests = [];

        // registered slot (world objects) collection,
        // to keep track of discovered slot ID's (children from Root slot with a tag),
        // and to request data for those in batches 
        // NOTE: byte value always 0, just wanted ConcurrentDic pattern
        private readonly ConcurrentDictionary<string, byte> registeredSlots = [];

        // Hacks
        Transform vRootTransform = new Transform(), pRootTransform = new Transform();

        public override async Task StartAsync(CancellationToken token)
        {
            // setup connections to resonite
            await ConnectToResonite(token);

            this.sendIntervalMs = 33;

            // call base (should return instantly)
            await base.StartAsync(token);

            // start tasks, and keep refs
            tasks.Add(ReceiveLoop(token));
            tasks.Add(GetRootLoop(token));
            tasks.Add(GetChildrenLoop(token));
        }

        private async Task ConnectToResonite(CancellationToken token)
        {
            // setup connection to ResoniteLink, for receiving
            await ConnectReceiveSocket(token);

            // setup connection to Resonite, for sending
            await ConnectSendSocket(token);
        }

        private async Task ConnectReceiveSocket(CancellationToken token)
        {
            uint inputPort;

            // connection to ResoniteLink 
            // used to obtain data from Resonite world
            while (!token.IsCancellationRequested)
            {
                // prompt for port to ResoniteLink world
                Console.Write("Enter port number ResoniteLink world: ");
                var input = Console.ReadLine();
                if (!uint.TryParse(input, out inputPort) || inputPort > 65535)
                {
                    Console.WriteLine("Invalid port number.\n");
                    continue;
                }

                // create new socket (per attempt, since it will break after failed attempt)
                DisposeReceiveSocket();
                receiveSocket = new ClientWebSocket();

                // attempt connect with timeout
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(5));

                try
                {
                    await receiveSocket.ConnectAsync(new Uri($"ws://localhost:{inputPort}"), cts.Token);

                    Id = GenerateId("resonite", "127.0.0.1", inputPort);

                    // set print state to false so it will reprint on a new disconnect
                    disconnectReceivePrinted = false;

                    Console.WriteLine("Connected to ResoniteLink!");

                    break;
                }
                catch (OperationCanceledException)
                {
                    DisposeReceiveSocket();

                    Console.WriteLine("Connection to ResoniteLink timed out.\n");
                    break;
                }
                catch (Exception ex)
                {
                    DisposeReceiveSocket();

                    Console.WriteLine($"Connection to ResoniteLink failed: {ex.Message}\n");
                    break;
                }
            }
        }

        private async Task ConnectSendSocket(CancellationToken token)
        {
            // setup connection to Resonite 
            // used to send data back to Resonite world
            while (!token.IsCancellationRequested)
            {
                try
                {
                    sendServer = new HttpListener();

                    sendServer.Prefixes.Add($"http://localhost:{resonitePort}/echo/");
                    sendServer.Start();

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var getContextTask = sendServer.GetContextAsync();
                    var timeoutTask = Task.Delay(TimeSpan.FromSeconds(10), cts.Token);

                    var completed = await Task.WhenAny(getContextTask, timeoutTask);

                    if (completed != getContextTask)
                    {
                        DisposeSendSocket();

                        Console.WriteLine("Connection to Resonite timed out.\n");
                        return;
                    }

                    var ctx = await getContextTask;

                    if (!ctx.Request.IsWebSocketRequest)
                    {
                        ctx.Response.StatusCode = 400;
                        ctx.Response.Close();

                        DisposeSendSocket();

                        Console.WriteLine($"Connection to Resonite failed: not a WebSocket Request.\n");
                        return;
                    }

                    HttpListenerWebSocketContext wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null);
                    sendSocket = wsCtx.WebSocket;

                    // set print state to false so it will reprint on a new disconnect
                    disconnectSendPrinted = false;

                    Console.WriteLine("Connected to Resonite!\n");
                    break;
                }
                catch (OperationCanceledException)
                {
                    DisposeSendSocket();

                    Console.WriteLine("Connection to Resonite timed out.\n");
                    break;
                }
                catch (Exception ex)
                {
                    DisposeSendSocket();

                    Console.WriteLine($"Connection to Resonite failed: {ex.Message}\n");
                    break;
                }
            }
        }

        private void DisposeReceiveSocket()
        {
            var old = receiveSocket;
            receiveSocket = null;
            old?.Abort();
            old?.Dispose();
        }

        private void DisposeSendSocket()
        {
            var old = sendSocket;
            sendSocket = null;
            old?.Abort();
            old?.Dispose();

            sendServer?.Stop();
            sendServer = null;
        }

        protected override async Task Send(CancellationToken token)
        {
            // if can't send, return and wait for next interval to retry
            if (!IsSendReady)
            {
                if (!disconnectSendPrinted)
                {
                    disconnectSendPrinted = true;
                    Console.WriteLine("Send connection to Resonite lost.");
                }

                return;
            }

            // RN: only send non-resonite users
            Dictionary<string, WorldObject> remoteRoots = new Dictionary<string, WorldObject>();

            // get update from world
            WorldUpdate update = worldModel.GetWorldModel(Id);

            foreach (var obj in update.objects)
            {
                if (obj.tag == "vRoot")
                {
                    if (remoteRoots.ContainsKey(obj.home))
                        remoteRoots[obj.home] = obj;
                    else
                        remoteRoots.Add(obj.home, obj);
                }
                else
                {
                    // FIXME: First implementation of sending data back through resonite link
                    if ( templateMap.ContainsKey(obj.tag))
                    {
                        if ( spawnedTemplates.ContainsKey(obj.id))
                        {
                            // already spawned, updateSlot (transform & variables)
                            // TODO: store all the ID's of the DynamicValueVariable<> components, so we can access them directly in the updateSlot message!
                            // This should be part of the ResoniteTemplateObject class
                            
                        }
                        else
                        {
                            // new object, spawn!
                            // TODO: Recreate the object in the Root based on the child json string we received from the Template.
                            // receiveSocket.SendAsync();
                        }
                    }
                }
            }

            // send msg per user per bone to resonite to update users
            // Optimized sending per user, incl. a 2ms delay after each send
            foreach (var user in update.users)
            {
                bool isLocalExceptRoot = false;
                if (user.data != null )
                {
                    foreach( var obj in user.data )
                    {
                        if (obj.name == "isLocalExceptRoot" && obj.value.GetBoolean() == true)
                        {
                            isLocalExceptRoot = true;
                            break;
                        }
                    }
                }

                List<string> messages = new List<string>();
                for (int i = 0; i < user.boneNames.Length; i++)
                {
                    var position = user.boneTransforms[i].position;
                    var rotation = user.boneTransforms[i].rotation;

                    // FIXME: This creates a zero position for some local positions?
                    if (remoteRoots.ContainsKey(user.home) && ( !isLocalExceptRoot || i == 0 ))
                    {
                        remoteRoots[user.home].transform.MakeRelative(ref position);
                        remoteRoots[user.home].transform.MakeRelative(ref rotation);
                    }

                    // Hack to compensate for users being vRoot Relatiive, and not pRootRelative
                    // TODO: Implement pRootRelative-ness for all clients?

                    // FIXME: The Offset's y-position is reverse from what it needs to be...
                    //  -> Why does this not affect X/Z in the same way?

                    // TODO: This calculation does NOT account for the space of the information, so some clients (e.g. Unreal) will need to pre-transform this before sending
                    //Vector3 offset = (vRootTransform.position - pRootTransform.position);
                    //offset.Y *= -1;
                    //position -= offset;

                    bool applyPosition = (!isLocalExceptRoot || i == 0);
                    var msg = string.Join(';', user.name, user.id, user.boneNames[i],
                        position.X, position.Y, position.Z, rotation.X, rotation.Y, rotation.Z, rotation.W, applyPosition
                    );

                    messages.Add(msg);
				}

                var totalMsg = string.Join('|', messages.ToArray());
                
				var socket = GetSendSocketOrThrow();
				await sendSocketLock.WaitAsync(token);
				try
				{
					await socket.SendAsync(Encoding.UTF8.GetBytes(totalMsg), WebSocketMessageType.Text, true, token);
				}
				finally
				{
					sendSocketLock.Release();
                    await Task.Delay(2);
				}
			}

        }

        public override void Receive(JsonElement msgRoot)
        {
            WorldUpdate update = new();

            JsonElement responses = msgRoot.GetProperty("responses");
            foreach (JsonElement slotNode in responses.EnumerateArray())
            {
                ParseSlot(slotNode, ref update);
            }

            worldModel.ApplyUpdate(WorldUpdateSource.Resonite, update);
        }

        private async Task ReceiveLoop(CancellationToken token)
        {
            var buffer = new byte[BUFFER_SIZE];

            while (!token.IsCancellationRequested)
            {
                // if can't receive, wait and retry
                if (!IsReceiveReady)
                {
                    if (!disconnectReceivePrinted)
                    {
                        disconnectReceivePrinted = true;
                        Console.WriteLine("Receive connection to Resonite lost.");
                    }

                    await Task.Delay(500, token);
                    continue;
                }

                try
                {
                    // get message by writing to memorystream as long
                    // as required to receive complete msg 
                    using var stream = new MemoryStream();

                    var socket = GetReceiveSocketOrThrow();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await socket.ReceiveAsync(buffer, token);

                        if (result.MessageType == WebSocketMessageType.Close)
                            return;

                        stream.Write(buffer, 0, result.Count);

                        if (stream.Length > MAX_MESSAGE_SIZE)
                            throw new InvalidOperationException("WebSocket message too large");

                    } while (!result.EndOfMessage);

                    string msg = Encoding.UTF8.GetString(stream.ToArray());

                    // extract message ID from JSON and add to pending requests
                    string? msgId = ExtractMessageID(msg);

                    if (msgId != null && pendingRequests.TryRemove(msgId, out var tcs))
                    {
                        tcs.TrySetResult(msg);
                    }
                    else
                    {
                        Console.WriteLine("Received untracked message: " + msg);
                    }
                }
                catch (OperationCanceledException)
                {
                    // normal shutdown
                    break;
                }
                catch (Exception ex)
                {
                    // exception, keep task running
                    // so we can attempt reconnect later on 
                    Console.WriteLine("Receive error: " + ex.Message);

                    DisposeReceiveSocket();
                }

                await Task.Delay(1, token);
            }
        }

        private async Task GetRootLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                // if can't receive, wait and retry
                if (!IsReceiveReady)
                {
                    await Task.Delay(500, token);
                    continue;
                }

                // get start time for this function
                // to account for time spent here when waiting for next interval
                var start = Stopwatch.GetTimestamp();

                // get Root slot data 
                var msg = BuildGetSlotMsg("Root", false, 0);
                string response = await SendRequestAsync(msg, "getSlot", token);

                // process response to extract child ID's and add to registered slots collection,
                // which will be used to request childern slot data in batch

                // get response as JSONElement 
                var jsonRoot = JsonDocument.Parse(response).RootElement;

                // error handling 
                if (!CheckJSONResponse(jsonRoot, "slotData"))
                    return;

                // get core data 
                var data = jsonRoot.GetProperty("data");

                // get ID's from all children, 
                // add to collection if not yet discovered
                var children = data.GetProperty("children").EnumerateArray();

                // check and add new slots if found
                foreach (var child in children)
                {
                    // add child id to registered slots
                    // but only interesseted in tagged children
                    var childID = child.GetProperty("id").GetString()!;
                    var childTag = child.GetProperty("tag").GetProperty("value").GetString();
                    var name = child.GetProperty("name").GetProperty("value").GetString()!;

                    if (string.IsNullOrEmpty(childTag) || string.IsNullOrEmpty(childID))
                    {
                        // Check if this is a user or not
                        if (name.StartsWith("User"))
                            registeredSlots.TryAdd(childID, 1);
                        else if (name.Equals("Templates") && !templatesParsed)
                        {                            
                            // Special case: request all of the children from this object exactly ONCE
                            // get Root slot data 
                            var templateMessage = BuildGetSlotMsg(childID, true, -1);
                            string templateResponse = await SendRequestAsync(templateMessage, "getSlot", token);

                            await HandleTemplateResponse(templateResponse, token);
                        }
                        continue;
                    }

                    registeredSlots.TryAdd(childID, 0);
                }

                // wait remaining time in interval, accounting for time spent processing
                await DelayRemainingAsync(start, RequestRootIntervalMs, token);
            }
        }

        private async Task HandleTemplateResponse(string templateResponse, CancellationToken token)
        {
            try
            {
                // get response as JSONElement 
                var jsonRoot = JsonDocument.Parse(templateResponse).RootElement;

                // error handling 
                if (!CheckJSONResponse(jsonRoot, "slotData"))
                    return;

                // get core data 
                var data = jsonRoot.GetProperty("data");

                // get ID's from all children, 
                // add to collection if not yet discovered
                var children = data.GetProperty("children").EnumerateArray();

                // Wipe our template map before we begin
                templateMap.Clear();

                foreach (var child in children)
                {
                    var childTag = child.GetProperty("tag").GetProperty("value").GetString();
                    if (!string.IsNullOrEmpty(childTag))
                    {
                        // Should never encounter duplicates
                        if ( templateMap.ContainsKey(childTag))
                            Console.WriteLine("Warning: duplicate tag in templateMap and Templates received from Resonite: " + childTag);
                        if (!templateMap.TryAdd(childTag, new ResoniteTemplateObject(childTag, child.ToString())))
                            Console.WriteLine("Error: failed to add template to map: " + childTag);
                        else
                            Console.WriteLine($"Added {childTag} to map: " + child.ToString());
                    }
                }

                // If succesful, store that we've completed this task (so we don't try it again)
                // If you want it to refresh, make sure you set this to false
                templatesParsed = true;

                // DEBUG: try to spawn a template object
                foreach( var template in templateMap )
                {
                    WorldObject obj = new WorldObject();
                    obj.home = "SOMEWHERE";
                    obj.name = "SomeObject";
                    obj.tag = "SomeTag";
                    obj.id = "test-id2";
                    obj.transform = new Transform(new Vector3(10,20,30), Quaternion.CreateFromYawPitchRoll(15, 25, 35), new Vector3(1, 2, 3));

                    await SpawnResoniteObject(template.Value, obj, token);
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("Error reading Template Response Json: " + e.Message);
            }
        }

        private async Task GetChildrenLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                // if can't receive, wait and retry
                if (!IsReceiveReady)
                {
                    await Task.Delay(500, token);
                    continue;
                }

                // get start time for this function
                // to account for time spent here when waiting for next interval
                var start = Stopwatch.GetTimestamp();

                // get a copy of the current registered slots to do batch operation on
                var snapshot = registeredSlots.Keys.ToList();

                // do batch operation: get slot on all registered id's
                var batchMsg = new DataModelOperationBatch
                {
                    MessageID = Guid.NewGuid().ToString(),
                    Operations = []
                };

                foreach (var childID in snapshot)
                {
                    batchMsg.Operations.Add(BuildGetSlotMsg(childID, true, (int)registeredSlots[childID]));
                }

                // wait to receive response
                string response = await SendRequestAsync(batchMsg, "dataModelOperationBatch", token);

                // get to core data from msg
                var jsonRoot = JsonDocument.Parse(response).RootElement;

                // error handling 
                if (!CheckJSONResponse(jsonRoot, "batchResponse"))
                    continue;

                Receive(jsonRoot);

                // wait remaining time in interval, accounting for time spent processing
                await DelayRemainingAsync(start, RequestChildIntervalMs, token);
            }
        }

        #region HELPERS
        private string? ExtractMessageID(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("sourceMessageId", out var idProp))
                    return idProp.GetString();
                return null;
            }
            catch
            {
                return null;
            }
        }

        private async Task<string> SendRequestAsync(Message msg, string type, CancellationToken token)
        {
            // if can't receive, throw exception,
            // shouldn't get here since loops check before sending, but just in case
            if (!IsReceiveReady)
            {
                throw new InvalidOperationException("Resonite socket not connected.");
            }

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!pendingRequests.TryAdd(msg.MessageID, tcs))
                throw new InvalidOperationException("Duplicate message id");

            byte[] bytes = GetMsgAsByteArray(msg, type);

            var socket = GetReceiveSocketOrThrow();
            await receiveSocketLock.WaitAsync(token);
            try
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, token);
            }
            finally
            {
                receiveSocketLock.Release();
            }

            // wait for response with timeout
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(10000, token));
            if (completed != tcs.Task)
            {
                if (pendingRequests.TryRemove(msg.MessageID, out var removed))
                    removed.TrySetCanceled(token);

                throw new TimeoutException("No response received");
            }

            return await tcs.Task;
        }

        private GetSlot BuildGetSlotMsg(string slotID, bool includeComponentData, int depth )
        {
            // build message to get slot with give ID
            return new GetSlot
            {
                MessageID = System.Guid.NewGuid().ToString(),
                SlotID = slotID,
                IncludeComponentData = includeComponentData,
                Depth = depth
            };
        }

        private async Task SpawnResoniteObject(ResoniteTemplateObject template, WorldObject obj, CancellationToken token)
        {
            // Construct new BatchOperation
            var batchMsg = new DataModelOperationBatch
            {
                MessageID = Guid.NewGuid().ToString(),
                Operations = []
            };

            // get to core data from msg
            var jsonRoot = JsonDocument.Parse(template.slotJsonString).RootElement;

            // Generated Resonite ID (for outer object, since we need to reference this)
            string resoniteID = System.Guid.NewGuid().ToString();

            // Root Components & Children
            List<Slot> children = GetChildrenFrom(jsonRoot);
            List<Component> components = GetComponentsFrom(jsonRoot);

            Slot rootSlot = new Slot()
            {
                Name = new Field_string() { Value = obj.name },
                Parent = new Reference() { TargetID = "Root" },
                Position = new Field_float3() { Value = new float3 { x = obj.transform.position.X, y = obj.transform.position.Y, z = obj.transform.position.Z } },
                Rotation = new Field_floatQ() { Value = new floatQ { x = obj.transform.rotation.X, y = obj.transform.rotation.Y, z = obj.transform.rotation.Z, w = obj.transform.rotation.W } },
                Scale = new Field_float3() { Value = new float3 { x = obj.transform.scale.X, y = obj.transform.scale.Y, z = obj.transform.scale.Z } },
                Children = children,  // Removed shortly after, only here to remove IDs
                // Components = components, // Stripped later on
                IsPersistent = new Field_bool { Value = false }
            };

            RemoveIDsFrom(rootSlot);
            rootSlot.ID = resoniteID;
            rootSlot.Children = null;

            // Root AddSlot Message
            AddSlot msg = new AddSlot
            {
                MessageID = System.Guid.NewGuid().ToString(),
                Data = rootSlot
            };

            batchMsg.Operations.Add(msg);   // initial AddSlot

            // Create AddSlot for object, and all children (add separately to Batch, with correct (newly created) parent ID's)
            if (children != null)
                AddSlotFromChildrenRecursive(children, rootSlot, ref batchMsg);

            // Send AddSlot to ReceiveSocket
            string response = await SendRequestAsync(batchMsg, "dataModelOperationBatch", token);

            // Check if Response is OK (otherwise error to Console)
            Console.WriteLine(response);

            // Add the spawned object to our spawnedTemplate map (linking the internal and resonite ids)

            // Construct new BatchOperation

            // Create AddComponent for object, and all children (add seperately to Batch, with correct (previously created) parent ID's)

            // Send AddComponent to ReceiveSocket
        }

        private void RemoveIDsFrom(Slot slot)
        {
            slot.ID = null;
            slot.IsActive?.ID = null;
            slot.IsPersistent?.ID = null;
            slot.Name?.ID = null;
            slot.OrderOffset?.ID = null;
            slot.Parent?.ID = null;
            slot.Position?.ID = null;
            slot.Rotation?.ID = null;
            slot.Scale?.ID = null;
            slot.Tag?.ID = null;

            if ( slot.Children != null )
                foreach ( Slot child in slot.Children)
                    RemoveIDsFrom(child);
        }

        private void AddSlotFromChildrenRecursive(List<Slot> children, Slot root, ref DataModelOperationBatch batch)
        {
            if (children == null) return;
            foreach (Slot child in children)
            {
                // TODO: strip components to a ref struct
                List<Slot> newChildren = child.Children;

                // Build AddSlot Message
                AddSlot msg = new AddSlot
                {
                    MessageID = System.Guid.NewGuid().ToString(),
                    Data = child
                };

                msg.Data.Parent = new Reference { TargetID = root.ID, TargetType = "[FrooxEngine]FrooxEngine.Slot]" };
                // TODO: strip children to a ref struct
                msg.Data.Children = null;
                msg.Data.Components = null;
                msg.Data.ID = System.Guid.NewGuid().ToString();

                msg.Data.IsPersistent = new Field_bool { Value = false };

                batch.Operations.Add(msg);

                if (newChildren != null )
                    AddSlotFromChildrenRecursive(newChildren, child, ref batch);
            }
        }

        private AddSlot BuildAddSlotMsg(ResoniteTemplateObject template, out string id, WorldObject obj, ref DataModelOperationBatch batch, bool useInputs = true, bool recursive = true)//, bool removeComponents = true)
        {
            // get to core data from msg
            var jsonRoot = JsonDocument.Parse(template.slotJsonString).RootElement;
            
            List<Component> components = GetComponentsFrom(jsonRoot);
            id = System.Guid.NewGuid().ToString();

            AddSlot msg = new AddSlot
            {
                MessageID = System.Guid.NewGuid().ToString(),
                Data = new Slot()
                {
                    ID = id,
                    Name = new Field_string() { Value = obj.name },
                    Parent = new Reference() { TargetID = "Root" },
                    Position = new Field_float3() { Value = new float3 { x = obj.transform.position.X, y = obj.transform.position.Y, z = obj.transform.position.Z } },
                    Rotation = new Field_floatQ() { Value = new floatQ { x = obj.transform.rotation.X, y = obj.transform.rotation.Y, z = obj.transform.rotation.Z, w = obj.transform.rotation.W } },
                    Scale = new Field_float3() { Value = new float3 { x = obj.transform.scale.X, y = obj.transform.scale.Y, z = obj.transform.scale.Z } },
                    // Children = children,  // Added in a subsequent part
                    Components = components, // Stripped later on
                    IsPersistent = new Field_bool { Value = false }
                }
            };

            //if ( removeComponents )
            //    RemoveComponentsIn(msg.Data);

            return msg;
        }

        private List<Component> GetComponentsFrom(JsonElement jsonRoot)
        {
            List<Component> retVal = new List<Component>();

            // get ID's from all children, 
            // add to collection if not yet discovered
            var components = jsonRoot.GetProperty("components");

            retVal = JsonSerializer.Deserialize<List<Component>>(components)!;

            return retVal;
        }

        private List<Slot> GetChildrenFrom(JsonElement jsonRoot)
        {
            List<Slot> retVal = new List<Slot>();

            // get ID's from all children,
            // add to collection if not yet discovered
            var children = jsonRoot.GetProperty("children");

            retVal = JsonSerializer.Deserialize<List<Slot>>(children)!;

            return retVal;
        }

        private void RemoveComponentsIn(Slot slot, bool recursive = true)
        {
            slot.Components = null;
            if (recursive && slot.Children != null)
                foreach (var child in slot.Children)
                    RemoveComponentsIn(child, recursive);
        }

        private byte[] GetMsgAsByteArray(Message msg, string type)
        {
            // serialize message to json 
            var jsonNode = JsonSerializer.SerializeToNode(msg)!;
            jsonNode["$type"] = type;
            string json = jsonNode.ToJsonString();

            // return byte arry 
            return Encoding.UTF8.GetBytes(json);
        }

        private bool CheckJSONResponse(JsonElement root, string expectedMsgType)
        {
            // check if response has expected type, success is true and no error info, otherwise log error and return false
            var responseType = root.GetProperty("$type").GetString();
            var succes = root.GetProperty("success").GetBoolean();
            var errorInfo = root.GetProperty("errorInfo").GetString();
            if (responseType != expectedMsgType || !succes || !string.IsNullOrEmpty(errorInfo))
            {
                Console.WriteLine($"Error in response, {responseType}: {errorInfo} - succes {succes}");
                return false;
            }

            return true;
        }

        private void ParseSlot(JsonElement slotNode, ref WorldUpdate worldUpdate)
        {
            WorldObject worldObject = new();

            // check if object was removed,
            // which is determined by data element's value being null 
            // additionally succes will be false, errorInfo will contain deleted slot id
            var dataElement = slotNode.GetProperty("data");
            if (dataElement.ValueKind == JsonValueKind.Null)
            {
                // check for error msg
                var errorToken = slotNode.TryGetProperty("errorInfo", out var errorProp) ? errorProp.GetString() : null;
                if (errorToken == null)
                {
                    Console.WriteLine("Bad GetSlot response, can't determine requested id or data. Node: " + slotNode.ToString());
                    return;
                }

                // attempt to get id from error msg
                // example msg: "Slot with ID 'Reso_11F' not found."
                var match = Regex.Match(errorToken, @"'(?<id>Reso_[^']+)'");
                if (!match.Success)
                {
                    Console.WriteLine("Bad GetSlot response, can't determine requested id or data. Node: " + slotNode.ToString());
                    return;
                }

                // set field world object 
                var objID = match.Groups["id"].Value;

                worldObject.id = match.Groups["id"].Value;
                worldObject.markedForRemoval = true;

                if (registeredSlots[objID] == 0) // object
                {
                    worldObject.id = match.Groups["id"].Value;
                    worldObject.markedForRemoval = true;

                    // do still add to the update, 
                    // since removing the object is in fact an update! 
                    worldUpdate.objects.Add(worldObject);
                }
                else // user
                {
                    
                }

                // remove from registered slots so we stop requesting updates  
                registeredSlots.TryRemove(worldObject.id, out _);

                return;
            }

            // Grab data from slot
            var id = dataElement.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var nameToken = dataElement.TryGetProperty("name", out var nameProp) && nameProp.TryGetProperty("value", out var nameVal) ? nameVal.GetString() : null;
            var tagToken = dataElement.TryGetProperty("tag", out var tagProp) && tagProp.TryGetProperty("value", out var tagVal) ? tagVal : (JsonElement?)null;
            // var posToken = dataElement.TryGetProperty("position", out var posProp) && posProp.TryGetProperty("value", out var posVal) ? posVal : (JsonElement?)null;
            // var rotToken = dataElement.TryGetProperty("rotation", out var rotProp) && rotProp.TryGetProperty("value", out var rotVal) ? rotVal : (JsonElement?)null;
            // var scaleToken = dataElement.TryGetProperty("scale", out var scaleProp) && scaleProp.TryGetProperty("value", out var scaleVal) ? scaleVal : (JsonElement?)null;

            // Skip if no id and/or tag
            var tagValue = tagToken?.GetString() ?? "Untagged";
            if (nameToken.StartsWith("User") && tagValue == "Untagged")
            {
                // Parse as a user!
                bool pRootRelative = dataElement.GetProperty("parent").GetProperty("targetId").ToString() != "Root";
                ParseUser(ref worldUpdate, pRootRelative);
                return;
            }
            if (id != "Root" && (id == null || string.IsNullOrEmpty(tagValue))) return;

            ParseObject(ref worldUpdate);

            void ParseObject( ref WorldUpdate worldUpdate)
            {
                Transform transform = ReadTransformFromSlot(dataElement);

                // Process components for variable data
                List<DataContainer> data = new List<DataContainer>();
                JsonElement components = dataElement.GetProperty("components");
                foreach (JsonElement component in components.EnumerateArray())
                {
                    //slotNode.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                    var type = component.GetProperty("componentType").GetString();
                    if (type.Contains("DynamicValueVariable<"))
                    {
                        JsonElement members = component.GetProperty("members");

                        // Get the variable from the template <>
                        int start = type.IndexOf("<");
                        int end = type.IndexOf(">");
                        string? inner = (start != -1 && end != -1 && end > start) ? type.Substring(start + 1, end - start - 1) : null;

                        string varType = inner == null ? "" : inner;
                        string? varName = members.GetProperty("VariableName").GetProperty("value").GetString();
                        JsonElement varValue = members.GetProperty("Value").GetProperty("value");

                        if (varName == null) continue;

                        data.Add(new DataContainer(varType, varName, varValue.Clone()));
                    }
                }

                worldObject.id = id;
                worldObject.tag = tagValue;
                worldObject.name = nameToken == null ? "no_name" : nameToken;
                worldObject.home = Id;
                worldObject.transform = transform;
                worldObject.data = [.. data];
                worldUpdate.objects.Add(worldObject);

                if (tagValue == "pRoot")
                {
                    // Store value for later use
                    pRootTransform = worldObject.transform;
                }
                if (tagValue == "vRoot")
                {
                    // Store value for later use
                    vRootTransform = worldObject.transform;
                }
            }

            void ParseUser( ref WorldUpdate worldUpdate, bool pRootRelative = false )
            {
                // Get Head, Left Hand & Right Hand
                UserData user = new();
                string name = nameToken.ToString();
                name = name.Split('>')[1].Split(' ')[0];
                user.id = name;
                user.name = nameToken;
                user.home = Id;
                user.boneTransforms = new Transform[3];
                user.boneNames = new string[3];
                user.data = new DataContainer[1];
                user.data[0] = new DataContainer("bool", "pRootRelative", pRootRelative ? JsonElement.Parse("true") : JsonElement.Parse("false"));

                Transform root = ReadTransformFromSlot(dataElement);

                var children = dataElement.GetProperty("children").EnumerateArray();
                foreach( var child in children )
                {
                    string nameString = child.GetProperty("name").GetProperty("value").ToString();
                    switch (nameString)
                    {
                        case "Head":
                            user.boneTransforms[0] = ReadTransformFromSlot(child);
                            user.boneTransforms[0].position = Vector3.Transform(user.boneTransforms[0].position, root.rotation) * root.scale + root.position;
                            user.boneTransforms[0].rotation *= root.rotation;
                            user.boneTransforms[0].scale *= root.scale;
                            user.boneNames[0] = "Head";
                            break;
                        case "Left Hand":
                            user.boneTransforms[1] = ReadTransformFromSlot(child);
                            user.boneTransforms[1].position = Vector3.Transform(user.boneTransforms[1].position, root.rotation) * root.scale + root.position;
                            user.boneTransforms[1].rotation *= root.rotation;
                            user.boneTransforms[1].scale *= root.scale;
                            user.boneNames[1] = "LHand";
                            break;
                        case "Right Hand":
                            user.boneTransforms[2] = ReadTransformFromSlot(child);
                            user.boneTransforms[2].position = Vector3.Transform(user.boneTransforms[2].position, root.rotation) * root.scale + root.position;
                            user.boneTransforms[2].rotation *= root.rotation;
                            user.boneTransforms[2].scale *= root.scale;
                            user.boneNames[2] = "RHand";
                            break;
                    }
                    // TODO: Recognize Vive Trackers by name (64-char string containing no dots or spaces)
                    //          Then inject them as "tracker..." with SN as tag (so we can map unique objects to them)
                    // QUESTION: Do we need to track them? Maybe not, as the world update should be consistent?
                    //              I'm guessing the rename before worldUpdate.Add will be stable (and thus recognize them on the other side)

                    // TODO: Figure out if this name is always the same (I sure hope so, but ... maybe not?)
                    if (nameString.Length == 64) // interpret this as a Vive Tracker
                    {
                        string shortName = nameString.Substring(0, 6);
                        WorldObject tracker = new();
                        tracker.id = ReadIDFromSlot(child); // TODO: Test!
                        tracker.tag = shortName;    // Maybe let the user change this?
                        tracker.name = "tracker-" + shortName;
                        tracker.home = Id;

                        // Get local position
                        tracker.transform = ReadTransformFromSlot(child);

                        // Calculate absolute position
                        tracker.transform.position = Vector3.Transform(tracker.transform.position, root.rotation) + root.position;
                        tracker.transform.rotation *= root.rotation;

                        // Inject empty data (do we need any data on this object?)
                        tracker.data = [.. new DataContainer[0]];

                        // Add to WorldUpdate
                        worldUpdate.objects.Add(tracker);
                    }
                }

                worldUpdate.users.Add(user);
            }
        }

        private string ReadIDFromSlot(JsonElement slot)
        {
            return slot.GetProperty("id").ToString();
        }

        private Transform ReadTransformFromSlot( JsonElement slot )
        {
            Transform transform = new();
            Vector3 position;
            Quaternion rotation;
            Vector3 scale;

            var posToken = slot.TryGetProperty("position", out var posProp) && posProp.TryGetProperty("value", out var posVal) ? posVal : (JsonElement?)null;
            var rotToken = slot.TryGetProperty("rotation", out var rotProp) && rotProp.TryGetProperty("value", out var rotVal) ? rotVal : (JsonElement?)null;
            var scaleToken = slot.TryGetProperty("scale", out var scaleProp) && scaleProp.TryGetProperty("value", out var scaleVal) ? scaleVal : (JsonElement?)null;

            if (posToken.HasValue)
            {
                float x = posToken.Value.TryGetProperty("x", out var px) ? px.GetSingle() : 0f;
                float y = posToken.Value.TryGetProperty("y", out var py) ? py.GetSingle() : 0f;
                float z = posToken.Value.TryGetProperty("z", out var pz) ? pz.GetSingle() : 0f;
                position = new Vector3(x, y, z);
                transform.position = position;
            }

            if (rotToken.HasValue)
            {
                float x = rotToken.Value.TryGetProperty("x", out var rx) ? rx.GetSingle() : 0f;
                float y = rotToken.Value.TryGetProperty("y", out var ry) ? ry.GetSingle() : 0f;
                float z = rotToken.Value.TryGetProperty("z", out var rz) ? rz.GetSingle() : 0f;
                float w = rotToken.Value.TryGetProperty("w", out var rw) ? rw.GetSingle() : 1f;
                rotation = new Quaternion(x, y, z, w);
                transform.rotation = rotation;
            }

            if (scaleToken.HasValue)
            {
                float x = scaleToken.Value.TryGetProperty("x", out var sx) ? sx.GetSingle() : 1f;
                float y = scaleToken.Value.TryGetProperty("y", out var sy) ? sy.GetSingle() : 1f;
                float z = scaleToken.Value.TryGetProperty("z", out var sz) ? sz.GetSingle() : 1f;
                scale = new Vector3(x, y, z);
                transform.scale = scale;
            }

            return transform;
        }

        private ClientWebSocket GetReceiveSocketOrThrow()
        {
            var socket = receiveSocket;

            if (socket == null || socket.State != WebSocketState.Open)
                throw new InvalidOperationException("Receive socket not connected.");

            return socket;
        }

        private WebSocket GetSendSocketOrThrow()
        {
            var socket = sendSocket;

            if (socket == null || socket.State != WebSocketState.Open)
                throw new InvalidOperationException("Send socket not connected.");

            return socket;
        }
        #endregion
    }
}

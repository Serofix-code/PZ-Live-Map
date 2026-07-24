using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace PZLiveMap;

public partial class MainWindow : Window
{
    private const string MapBaseUrl = "https://map.projectzomboid.com/";
    private readonly string coordinateFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Zomboid", "Lua", "PZLiveMap_Player.json");
    private readonly string commandFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Zomboid", "Lua", "PZLiveMap_Command.json");
    private readonly string markersFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PZLiveMap", "markers.json");
    private readonly string waypointFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PZLiveMap", "waypoint.json");
    private readonly DispatcherTimer pollTimer;
    private readonly List<SavedMarker> savedMarkers = [];
    private bool mapReady;
    private bool positionReadInProgress;
    private long lastGameCheck;
    private int? gameProcessId;
    private int? attachedProcessId;
    private int? attachingProcessId;
    private long lastAttachAttempt;
    private string nativeStatus = "Native attachment idle";
    private PlayerPosition? lastPosition;
    private SavedWaypoint? activeWaypoint;

    public MainWindow()
    {
        InitializeComponent();
        LoadSavedMarkers();
        LoadWaypoint();
        pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        pollTimer.Tick += PollTimer_Tick;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            string webViewData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PZLiveMap", "WebView2");
            CoreWebView2Environment environment =
                await CoreWebView2Environment.CreateAsync(userDataFolder: webViewData);
            await MapView.EnsureCoreWebView2Async(environment);
            MapView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            MapView.CoreWebView2.Settings.IsStatusBarEnabled = true;
            MapView.CoreWebView2.Settings.IsWebMessageEnabled = true;
            MapView.CoreWebView2.WebMessageReceived += MapView_WebMessageReceived;
            NavigateTo(8094, 11516, 8);
            pollTimer.Start();
        }
        catch (Exception ex)
        {
            LoadingText.Text = "The Microsoft Edge WebView2 runtime is required.\n" + ex.Message;
        }
    }

    private void PollTimer_Tick(object? sender, EventArgs e)
    {
        CheckGameProcess();
        ReadLivePosition();
    }

    private void CheckGameProcess()
    {
        long now = Environment.TickCount64;
        if (now - lastGameCheck < 1000) return;
        lastGameCheck = now;

        Process? process = Process.GetProcessesByName("ProjectZomboid64").FirstOrDefault()
            ?? Process.GetProcessesByName("ProjectZomboid32").FirstOrDefault()
            ?? Process.GetProcessesByName("ProjectZomboid").FirstOrDefault();

        gameProcessId = process?.Id;
        if (process is null)
        {
            attachedProcessId = null;
            attachingProcessId = null;
            nativeStatus = "Native attachment idle";
        }
        else if (attachedProcessId != process.Id
                 && attachingProcessId != process.Id
                 && now - lastAttachAttempt >= 5000)
        {
            StartNativeAttachment(process.Id);
        }

        GameStatusText.Text = process is null
            ? "Project Zomboid is not running"
            : attachedProcessId == process.Id
                ? $"Native attachment active (PID {process.Id})"
                : $"{nativeStatus} (PID {process.Id})";
        GameStatusText.Foreground = process is null
            ? System.Windows.Media.Brushes.IndianRed
            : attachedProcessId == process.Id
                ? System.Windows.Media.Brushes.LightGreen
                : System.Windows.Media.Brushes.Gold;
    }

    private async void StartNativeAttachment(int processId)
    {
        string appDirectory = AppContext.BaseDirectory;
        string loaderPath = Path.Combine(appDirectory, "PZLiveMap.Loader.exe");
        string agentPath = Path.Combine(appDirectory, "PZLiveMap.NativeAgent.dll");
        lastAttachAttempt = Environment.TickCount64;

        if (!File.Exists(loaderPath) || !File.Exists(agentPath))
        {
            nativeStatus = "Native files missing; bridge fallback available";
            return;
        }

        attachingProcessId = processId;
        nativeStatus = "Attaching native coordinate agent";
        try
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = loaderPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("--pid");
            startInfo.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--agent");
            startInfo.ArgumentList.Add(agentPath);
            startInfo.ArgumentList.Add("--output");
            startInfo.ArgumentList.Add(coordinateFile);

            using Process? loader = Process.Start(startInfo);
            if (loader is null)
            {
                nativeStatus = "Could not start native loader";
                return;
            }

            Task<string> outputTask = loader.StandardOutput.ReadToEndAsync();
            Task<string> errorTask = loader.StandardError.ReadToEndAsync();
            await loader.WaitForExitAsync();
            string output = (await outputTask).Trim();
            string error = (await errorTask).Trim();

            if (loader.ExitCode == 0 && gameProcessId == processId)
            {
                attachedProcessId = processId;
                nativeStatus = "Native attachment active";
            }
            else
            {
                string detail = string.IsNullOrWhiteSpace(error) ? output : error;
                nativeStatus = string.IsNullOrWhiteSpace(detail)
                    ? $"Native attachment failed ({loader.ExitCode})"
                    : $"Native attachment failed: {detail.Split('\n').Last().Trim()}";
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
                                   or System.ComponentModel.Win32Exception)
        {
            nativeStatus = $"Native attachment failed: {ex.Message}";
        }
        finally
        {
            if (attachingProcessId == processId)
                attachingProcessId = null;
        }
    }

    private async void ReadLivePosition()
    {
        if (positionReadInProgress)
            return;

        if (gameProcessId is null || !File.Exists(coordinateFile))
        {
            CoordinateText.Text = gameProcessId is null
                ? "No live coordinates"
                : "Waiting for live coordinates…";
            return;
        }

        positionReadInProgress = true;
        try
        {
            DateTime written = File.GetLastWriteTimeUtc(coordinateFile);
            if (DateTime.UtcNow - written > TimeSpan.FromSeconds(4))
            {
                CoordinateText.Text = "Coordinate data is stale—load into a game";
                return;
            }

            await using FileStream stream = new(coordinateFile, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            PlayerPosition? position = await JsonSerializer.DeserializeAsync<PlayerPosition>(stream);
            if (position is null
                || lastPosition is not null && position.timestamp <= lastPosition.timestamp)
            {
                return;
            }

            bool moved = lastPosition is null
                || Math.Abs(position.x - lastPosition.x) > 0.03
                || Math.Abs(position.y - lastPosition.y) > 0.03
                || position.z != lastPosition.z;
            lastPosition = position;
            XBox.Text = Math.Round(position.x).ToString(CultureInfo.InvariantCulture);
            YBox.Text = Math.Round(position.y).ToString(CultureInfo.InvariantCulture);
            CoordinateText.Text = $"Player: {position.x:F1}, {position.y:F1}  Floor {position.z}";

            if (mapReady && moved)
                await UpdateMapMarker(position, FollowButton.IsChecked == true);
        }
        catch (IOException)
        {
            // The native agent or Lua bridge may be replacing the tiny file now.
        }
        catch (JsonException)
        {
            // Retry on the next poll if a write was observed between open and read.
        }
        catch (InvalidOperationException)
        {
            mapReady = false;
        }
        finally
        {
            positionReadInProgress = false;
        }
    }

    private async Task UpdateMapMarker(PlayerPosition position, bool follow)
    {
        string x = position.x.ToString(CultureInfo.InvariantCulture);
        string y = position.y.ToString(CultureInfo.InvariantCulture);
        string shouldFollow = follow ? "true" : "false";
        string script = $$"""
            (() => {
              if (!window.g || !window.c || !g.viewer || !g.base_map) return "waiting";
              const tiled = g.viewer.world.getItemAt(0);
              if (!tiled) return "waiting";
              const imagePoint = c.squareToImagePoint({{x}}, {{y}});
              const point = tiled.imageToViewportCoordinates(imagePoint.x, imagePoint.y);
              let marker = document.getElementById("pz-live-player-marker");
              if (!marker) {
                marker = document.createElement("div");
                marker.id = "pz-live-player-marker";
                marker.title = "Your live position";
                marker.style.cssText = "width:22px;height:22px;border-radius:50%;background:#e53935;border:3px solid white;box-shadow:0 0 0 2px #111,0 2px 10px #000;box-sizing:border-box;";
                g.viewer.addOverlay({ element: marker, location: point, placement: OpenSeadragon.Placement.CENTER, checkResize: false });
              } else {
                g.viewer.updateOverlay(marker, point, OpenSeadragon.Placement.CENTER);
              }
              if ({{shouldFollow}}) g.viewer.viewport.panTo(point, true);
              if (window.__pzUpdateWaypointGuide) {
                window.__pzUpdateWaypointGuide({{x}}, {{y}});
              }
              return "ok";
            })();
            """;
        await MapView.CoreWebView2.ExecuteScriptAsync(script);
    }

    private async Task InstallMapContextMenu()
    {
        string script = """
            (() => {
              if (window.__pzLiveMapContextMenuInstalled) return "installed";
              window.__pzLiveMapContextMenuInstalled = true;

              const install = () => {
                if (!window.g || !window.c || !window.OpenSeadragon || !g.viewer || !g.viewer.canvas) {
                  window.setTimeout(install, 250);
                  return;
                }

                const menu = document.createElement("div");
                menu.id = "pz-live-map-context-menu";
                menu.style.cssText = "display:none;position:fixed;z-index:2147483647;min-width:190px;padding:6px;background:#20242b;border:1px solid #555d68;border-radius:7px;box-shadow:0 8px 28px #000b;color:#f2f2f2;font:13px Segoe UI,sans-serif;";

                const location = document.createElement("div");
                location.style.cssText = "padding:5px 8px 7px;color:#adb5bf;font-size:12px;";
                menu.appendChild(location);

                const teleport = document.createElement("button");
                teleport.type = "button";
                teleport.textContent = "Teleport here";
                teleport.style.cssText = "display:block;width:100%;padding:8px 10px;border:0;border-radius:5px;background:#b53a36;color:white;text-align:left;font:600 13px Segoe UI,sans-serif;cursor:pointer;";
                teleport.addEventListener("mouseenter", () => teleport.style.background = "#d04741");
                teleport.addEventListener("mouseleave", () => teleport.style.background = "#b53a36");
                menu.appendChild(teleport);

                const addMarker = document.createElement("button");
                addMarker.type = "button";
                addMarker.textContent = "Add persistent marker…";
                addMarker.style.cssText = "display:block;width:100%;margin-top:5px;padding:8px 10px;border:1px solid #59616c;border-radius:5px;background:#313740;color:#f2f2f2;text-align:left;font:600 13px Segoe UI,sans-serif;cursor:pointer;";
                addMarker.addEventListener("mouseenter", () => addMarker.style.background = "#424a55");
                addMarker.addEventListener("mouseleave", () => addMarker.style.background = "#313740");
                menu.appendChild(addMarker);

                const setWaypoint = document.createElement("button");
                setWaypoint.type = "button";
                setWaypoint.textContent = "Set waypoint";
                setWaypoint.style.cssText = "display:block;width:100%;margin-top:5px;padding:8px 10px;border:1px solid #3f80bc;border-radius:5px;background:#245f94;color:white;text-align:left;font:600 13px Segoe UI,sans-serif;cursor:pointer;";
                setWaypoint.addEventListener("mouseenter", () => setWaypoint.style.background = "#2f79ba");
                setWaypoint.addEventListener("mouseleave", () => setWaypoint.style.background = "#245f94");
                menu.appendChild(setWaypoint);
                document.body.appendChild(menu);

                let target = null;
                const hide = () => { menu.style.display = "none"; target = null; };

                document.addEventListener("pointerdown", event => {
                  if (menu.style.display !== "none" && !menu.contains(event.target)) hide();
                }, true);

                document.addEventListener("contextmenu", event => {
                  if (!g.viewer.canvas.contains(event.target)) return;
                  event.preventDefault();
                  event.stopImmediatePropagation();

                  const mouse = OpenSeadragon.getMousePosition(event);
                  const offset = OpenSeadragon.getElementOffset(g.viewer.canvas);
                  const square = c.getSquare({ position: mouse.minus(offset) });
                  if (!Array.isArray(square) || square.length < 2
                      || !Number.isFinite(square[0]) || !Number.isFinite(square[1])) return;

                  target = { x: square[0], y: square[1] };
                  location.textContent = `X ${Math.round(target.x)}, Y ${Math.round(target.y)}`;
                  menu.style.left = `${Math.min(event.clientX, window.innerWidth - 210)}px`;
                  menu.style.top = `${Math.min(event.clientY, window.innerHeight - 190)}px`;
                  menu.style.display = "block";
                }, true);

                menu.addEventListener("contextmenu", event => event.preventDefault());
                teleport.addEventListener("click", () => {
                  if (target && window.chrome?.webview) {
                    chrome.webview.postMessage({
                      type: "teleport",
                      x: target.x,
                      y: target.y
                    });
                  }
                  hide();
                });

                addMarker.addEventListener("click", () => {
                  if (!target || !window.chrome?.webview) {
                    hide();
                    return;
                  }
                  const name = window.prompt("Marker name", "Car");
                  if (name && name.trim()) {
                    chrome.webview.postMessage({
                      type: "add-marker",
                      name: name.trim(),
                      x: target.x,
                      y: target.y
                    });
                  }
                  hide();
                });

                setWaypoint.addEventListener("click", () => {
                  if (target && window.chrome?.webview) {
                    chrome.webview.postMessage({
                      type: "set-waypoint",
                      x: target.x,
                      y: target.y
                    });
                  }
                  hide();
                });
              };

              install();
              return "ok";
            })();
            """;
        await MapView.CoreWebView2.ExecuteScriptAsync(script);
    }

    private async void MapView_WebMessageReceived(
        object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!Uri.TryCreate(e.Source, UriKind.Absolute, out Uri? source)
            || source.Scheme != Uri.UriSchemeHttps
            || !source.Host.Equals("map.projectzomboid.com", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            using JsonDocument message = JsonDocument.Parse(e.WebMessageAsJson);
            JsonElement root = message.RootElement;
            if (!root.TryGetProperty("type", out JsonElement typeElement))
            {
                return;
            }

            string? type = typeElement.GetString();
            if (type == "remove-marker")
            {
                if (root.TryGetProperty("id", out JsonElement idElement)
                    && Guid.TryParse(idElement.GetString(), out Guid id))
                {
                    SavedMarker? marker = savedMarkers.FirstOrDefault(item => item.id == id);
                    if (marker is not null)
                    {
                        savedMarkers.Remove(marker);
                        await SaveMarkers();
                        await SyncSavedMarkers();
                        CoordinateText.Text = $"Removed marker: {marker.name}";
                    }
                }
                return;
            }

            if (type == "clear-waypoint")
            {
                activeWaypoint = null;
                await SaveWaypoint();
                await SyncWaypoint();
                CoordinateText.Text = "Waypoint cleared";
                return;
            }

            if ((type != "teleport" && type != "add-marker" && type != "set-waypoint")
                || !root.TryGetProperty("x", out JsonElement xElement)
                || !root.TryGetProperty("y", out JsonElement yElement)
                || !xElement.TryGetDouble(out double x)
                || !yElement.TryGetDouble(out double y)
                || !double.IsFinite(x) || !double.IsFinite(y)
                || x < -1000 || x > 100000 || y < -1000 || y > 100000)
            {
                return;
            }

            double targetX = Math.Floor(x) + 0.5;
            double targetY = Math.Floor(y) + 0.5;
            int targetZ = lastPosition?.z ?? 0;

            if (type == "set-waypoint")
            {
                activeWaypoint = new SavedWaypoint
                {
                    x = targetX,
                    y = targetY,
                    z = targetZ
                };
                await SaveWaypoint();
                await SyncWaypoint();
                CoordinateText.Text =
                    $"Waypoint set: {targetX:F1}, {targetY:F1}  Floor {targetZ}";
                return;
            }

            if (type == "add-marker")
            {
                if (!root.TryGetProperty("name", out JsonElement nameElement))
                    return;

                string name = (nameElement.GetString() ?? string.Empty).Trim();
                if (name.Length == 0)
                    return;
                if (name.Length > 40)
                    name = name[..40];

                savedMarkers.Add(new SavedMarker
                {
                    id = Guid.NewGuid(),
                    name = name,
                    x = targetX,
                    y = targetY,
                    z = targetZ
                });
                await SaveMarkers();
                await SyncSavedMarkers();
                CoordinateText.Text = $"Added marker: {name}";
                return;
            }

            if (gameProcessId is null || attachedProcessId != gameProcessId)
            {
                CoordinateText.Text = "Native attachment is required for teleport";
                return;
            }

            string temporary = commandFile + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(commandFile)!);
            string json = JsonSerializer.Serialize(new
            {
                action = "teleport",
                x = targetX,
                y = targetY,
                z = targetZ,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            await File.WriteAllTextAsync(temporary, json);
            File.Move(temporary, commandFile, true);
            CoordinateText.Text =
                $"Teleport requested: {targetX:F1}, {targetY:F1}  Floor {targetZ}";
        }
        catch (Exception ex) when (ex is IOException or JsonException
                                   or UnauthorizedAccessException)
        {
            CoordinateText.Text = $"Teleport failed: {ex.Message}";
        }
    }

    private void LoadSavedMarkers()
    {
        try
        {
            if (!File.Exists(markersFile))
                return;

            List<SavedMarker>? loaded =
                JsonSerializer.Deserialize<List<SavedMarker>>(File.ReadAllText(markersFile));
            if (loaded is not null)
                savedMarkers.AddRange(loaded.Where(marker =>
                    marker.id != Guid.Empty
                    && !string.IsNullOrWhiteSpace(marker.name)
                    && double.IsFinite(marker.x)
                    && double.IsFinite(marker.y)));
        }
        catch (Exception ex) when (ex is IOException or JsonException
                                   or UnauthorizedAccessException)
        {
            // A damaged marker file should not prevent the map from opening.
        }
    }

    private async Task SaveMarkers()
    {
        string directory = Path.GetDirectoryName(markersFile)!;
        Directory.CreateDirectory(directory);
        string temporary = markersFile + ".tmp";
        string json = JsonSerializer.Serialize(
            savedMarkers,
            new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(temporary, json);
        File.Move(temporary, markersFile, true);
    }

    private async Task SyncSavedMarkers()
    {
        if (!mapReady || MapView.CoreWebView2 is null)
            return;

        string markersJson = JsonSerializer.Serialize(savedMarkers);
        string script = $$"""
            (() => {
              if (!window.g || !window.c || !g.viewer || !g.base_map) return "waiting";
              const tiled = g.viewer.world.getItemAt(0);
              if (!tiled) return "waiting";

              const markers = {{markersJson}};
              const wanted = new Set(markers.map(marker => marker.id));

              document.querySelectorAll('[data-pz-live-saved-marker="true"]').forEach(element => {
                if (!wanted.has(element.dataset.markerId)) {
                  g.viewer.removeOverlay(element);
                  element.remove();
                }
              });

              for (const saved of markers) {
                const elementId = `pz-live-saved-${saved.id}`;
                let element = document.getElementById(elementId);
                if (!element) {
                  element = document.createElement("div");
                  element.id = elementId;
                  element.dataset.pzLiveSavedMarker = "true";
                  element.dataset.markerId = saved.id;
                  element.style.cssText = "display:flex;align-items:center;gap:5px;max-width:220px;padding:4px 5px 4px 7px;border:2px solid #f5f5f5;border-radius:14px;background:#2667b8;color:white;box-shadow:0 2px 8px #000b;font:600 12px Segoe UI,sans-serif;white-space:nowrap;";

                  const dot = document.createElement("span");
                  dot.textContent = "◆";
                  dot.style.cssText = "color:#ffd45b;font-size:12px;";
                  element.appendChild(dot);

                  const label = document.createElement("span");
                  label.dataset.role = "label";
                  label.style.cssText = "overflow:hidden;text-overflow:ellipsis;";
                  element.appendChild(label);

                  const remove = document.createElement("button");
                  remove.type = "button";
                  remove.title = "Remove marker";
                  remove.textContent = "×";
                  remove.style.cssText = "width:18px;height:18px;padding:0;border:0;border-radius:50%;background:#0005;color:white;font:700 14px/16px Segoe UI,sans-serif;cursor:pointer;";
                  remove.addEventListener("pointerdown", event => event.stopPropagation());
                  remove.addEventListener("click", event => {
                    event.preventDefault();
                    event.stopPropagation();
                    if (window.chrome?.webview) {
                      chrome.webview.postMessage({
                        type: "remove-marker",
                        id: element.dataset.markerId
                      });
                    }
                  });
                  element.appendChild(remove);
                  g.viewer.addOverlay({
                    element,
                    location: new OpenSeadragon.Point(0, 0),
                    placement: OpenSeadragon.Placement.CENTER,
                    checkResize: false
                  });
                }

                const label = element.querySelector('[data-role="label"]');
                if (label) label.textContent = saved.name;
                element.title = `${saved.name} — X ${saved.x}, Y ${saved.y}`;
                const imagePoint = c.squareToImagePoint(saved.x, saved.y);
                const point = tiled.imageToViewportCoordinates(imagePoint.x, imagePoint.y);
                g.viewer.updateOverlay(element, point, OpenSeadragon.Placement.CENTER);
              }
              return markers.length;
            })();
            """;
        await MapView.CoreWebView2.ExecuteScriptAsync(script);
    }

    private void LoadWaypoint()
    {
        try
        {
            if (!File.Exists(waypointFile))
                return;

            SavedWaypoint? loaded =
                JsonSerializer.Deserialize<SavedWaypoint>(File.ReadAllText(waypointFile));
            if (loaded is not null
                && double.IsFinite(loaded.x)
                && double.IsFinite(loaded.y))
            {
                activeWaypoint = loaded;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException
                                   or UnauthorizedAccessException)
        {
            // A damaged waypoint file should not prevent the map from opening.
        }
    }

    private async Task SaveWaypoint()
    {
        if (activeWaypoint is null)
        {
            if (File.Exists(waypointFile))
                File.Delete(waypointFile);
            return;
        }

        string directory = Path.GetDirectoryName(waypointFile)!;
        Directory.CreateDirectory(directory);
        string temporary = waypointFile + ".tmp";
        await File.WriteAllTextAsync(
            temporary,
            JsonSerializer.Serialize(activeWaypoint, new JsonSerializerOptions
            {
                WriteIndented = true
            }));
        File.Move(temporary, waypointFile, true);
    }

    private async Task SyncWaypoint()
    {
        if (!mapReady || MapView.CoreWebView2 is null)
            return;

        string waypointJson = JsonSerializer.Serialize(activeWaypoint);
        string playerJson = JsonSerializer.Serialize(lastPosition is null
            ? null
            : new { lastPosition.x, lastPosition.y });
        string script = $$"""
            (() => {
              if (!window.g || !window.c || !g.viewer || !g.base_map) return "waiting";
              const tiled = g.viewer.world.getItemAt(0);
              if (!tiled) return "waiting";
              const waypoint = {{waypointJson}};
              const initialPlayer = {{playerJson}};

              const removeGuide = () => {
                const pin = document.getElementById("pz-live-waypoint-marker");
                if (pin) {
                  g.viewer.removeOverlay(pin);
                  pin.remove();
                }
                document.getElementById("pz-live-waypoint-line")?.remove();
                document.getElementById("pz-live-waypoint-hud")?.remove();
                window.__pzWaypoint = null;
                window.__pzLastWaypointPlayer = null;
              };

              if (!waypoint) {
                removeGuide();
                return "cleared";
              }

              window.__pzWaypoint = waypoint;
              let pin = document.getElementById("pz-live-waypoint-marker");
              if (!pin) {
                pin = document.createElement("div");
                pin.id = "pz-live-waypoint-marker";
                pin.style.cssText = "display:flex;align-items:center;gap:5px;padding:5px 6px 5px 8px;border:3px solid white;border-radius:16px;background:#1685df;color:white;box-shadow:0 2px 10px #000c;font:700 12px Segoe UI,sans-serif;white-space:nowrap;";

                const icon = document.createElement("span");
                icon.textContent = "◆";
                icon.style.color = "#bfe6ff";
                pin.appendChild(icon);

                const label = document.createElement("span");
                label.textContent = "Waypoint";
                pin.appendChild(label);

                const clear = document.createElement("button");
                clear.type = "button";
                clear.title = "Clear waypoint";
                clear.textContent = "×";
                clear.style.cssText = "width:19px;height:19px;padding:0;border:0;border-radius:50%;background:#0006;color:white;font:700 15px/17px Segoe UI,sans-serif;cursor:pointer;";
                clear.addEventListener("pointerdown", event => event.stopPropagation());
                clear.addEventListener("click", event => {
                  event.preventDefault();
                  event.stopPropagation();
                  window.chrome?.webview?.postMessage({ type: "clear-waypoint" });
                });
                pin.appendChild(clear);
                g.viewer.addOverlay({
                  element: pin,
                  location: new OpenSeadragon.Point(0, 0),
                  placement: OpenSeadragon.Placement.CENTER,
                  checkResize: false
                });
              }

              const waypointImage = c.squareToImagePoint(waypoint.x, waypoint.y);
              const waypointPoint =
                tiled.imageToViewportCoordinates(waypointImage.x, waypointImage.y);
              g.viewer.updateOverlay(
                pin, waypointPoint, OpenSeadragon.Placement.CENTER);

              let svg = document.getElementById("pz-live-waypoint-line");
              if (!svg) {
                svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
                svg.id = "pz-live-waypoint-line";
                svg.style.cssText = "position:absolute;inset:0;width:100%;height:100%;z-index:40;pointer-events:none;overflow:hidden;";
                const line = document.createElementNS("http://www.w3.org/2000/svg", "line");
                line.dataset.role = "route";
                line.setAttribute("stroke", "#29a3ff");
                line.setAttribute("stroke-width", "5");
                line.setAttribute("stroke-linecap", "round");
                line.setAttribute("stroke-dasharray", "10 8");
                line.setAttribute("filter", "drop-shadow(0 1px 2px #000)");
                svg.appendChild(line);
                g.viewer.container.appendChild(svg);
              }

              let hud = document.getElementById("pz-live-waypoint-hud");
              if (!hud) {
                hud = document.createElement("div");
                hud.id = "pz-live-waypoint-hud";
                hud.style.cssText = "position:absolute;top:12px;left:50%;transform:translateX(-50%);z-index:60;display:flex;align-items:center;gap:8px;padding:7px 10px;border:1px solid #61b9ff;border-radius:16px;background:#10283ee8;color:white;box-shadow:0 3px 12px #0009;font:700 13px Segoe UI,sans-serif;pointer-events:auto;";
                const text = document.createElement("span");
                text.dataset.role = "text";
                hud.appendChild(text);
                const clear = document.createElement("button");
                clear.type = "button";
                clear.title = "Clear waypoint";
                clear.textContent = "×";
                clear.style.cssText = "width:19px;height:19px;padding:0;border:0;border-radius:50%;background:#ffffff24;color:white;font:700 15px/17px Segoe UI,sans-serif;cursor:pointer;";
                clear.addEventListener("click", () =>
                  window.chrome?.webview?.postMessage({ type: "clear-waypoint" }));
                hud.appendChild(clear);
                g.viewer.container.appendChild(hud);
              }

              window.__pzUpdateWaypointGuide = (playerX, playerY) => {
                if (!window.__pzWaypoint) return;
                window.__pzLastWaypointPlayer = { x: playerX, y: playerY };
                const target = window.__pzWaypoint;
                const playerImage = c.squareToImagePoint(playerX, playerY);
                const targetImage = c.squareToImagePoint(target.x, target.y);
                const playerPoint =
                  tiled.imageToViewportCoordinates(playerImage.x, playerImage.y);
                const targetPoint =
                  tiled.imageToViewportCoordinates(targetImage.x, targetImage.y);
                const playerPixel = g.viewer.viewport.pixelFromPoint(playerPoint, true);
                const targetPixel = g.viewer.viewport.pixelFromPoint(targetPoint, true);

                const width = g.viewer.container.clientWidth;
                const height = g.viewer.container.clientHeight;
                const margin = 24;
                const dxPixels = targetPixel.x - playerPixel.x;
                const dyPixels = targetPixel.y - playerPixel.y;
                let scale = 1;
                if (dxPixels > 0) scale = Math.min(scale, (width - margin - playerPixel.x) / dxPixels);
                if (dxPixels < 0) scale = Math.min(scale, (margin - playerPixel.x) / dxPixels);
                if (dyPixels > 0) scale = Math.min(scale, (height - margin - playerPixel.y) / dyPixels);
                if (dyPixels < 0) scale = Math.min(scale, (margin - playerPixel.y) / dyPixels);
                scale = Math.max(0, Math.min(1, scale));

                const endX = playerPixel.x + dxPixels * scale;
                const endY = playerPixel.y + dyPixels * scale;
                const line = document.querySelector(
                  '#pz-live-waypoint-line [data-role="route"]');
                if (line) {
                  line.setAttribute("x1", playerPixel.x);
                  line.setAttribute("y1", playerPixel.y);
                  line.setAttribute("x2", endX);
                  line.setAttribute("y2", endY);
                }

                const dx = target.x - playerX;
                const dy = target.y - playerY;
                const distance = Math.hypot(dx, dy);
                const degrees = (Math.atan2(dx, -dy) * 180 / Math.PI + 360) % 360;
                const directions = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];
                const direction = directions[Math.round(degrees / 45) % 8];
                const text = document.querySelector(
                  '#pz-live-waypoint-hud [data-role="text"]');
                if (text) {
                  text.textContent = distance < 2
                    ? "Waypoint reached"
                    : `Waypoint • ${Math.round(distance)} tiles • ${direction}`;
                }
              };

              if (!window.__pzWaypointHandlersInstalled) {
                window.__pzWaypointHandlersInstalled = true;
                const refresh = () => {
                  const player = window.__pzLastWaypointPlayer;
                  if (player && window.__pzUpdateWaypointGuide) {
                    window.__pzUpdateWaypointGuide(player.x, player.y);
                  }
                };
                g.viewer.addHandler("animation", refresh);
                g.viewer.addHandler("resize", refresh);
              }

              if (initialPlayer) {
                window.__pzUpdateWaypointGuide(initialPlayer.x, initialPlayer.y);
              }
              return "ok";
            })();
            """;
        await MapView.CoreWebView2.ExecuteScriptAsync(script);
    }

    private void NavigateTo(double x, double y, int zoom)
    {
        mapReady = false;
        LoadingPanel.Visibility = Visibility.Visible;
        string sx = Math.Round(x).ToString(CultureInfo.InvariantCulture);
        string sy = Math.Round(y).ToString(CultureInfo.InvariantCulture);
        MapView.Source = new Uri($"{MapBaseUrl}?{sx}x{sy}x{zoom}&version=Build+41");
    }

    private async void MapView_NavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        mapReady = e.IsSuccess;
        LoadingPanel.Visibility = e.IsSuccess ? Visibility.Collapsed : Visibility.Visible;
        if (!e.IsSuccess)
        {
            LoadingText.Text = $"Could not load the map ({e.WebErrorStatus}).";
            return;
        }

        await InstallMapContextMenu();
        await SyncSavedMarkers();
        await SyncWaypoint();
        if (lastPosition is not null)
            await UpdateMapMarker(lastPosition, FollowButton.IsChecked == true);
    }

    private void GoButton_Click(object sender, RoutedEventArgs e)
    {
        if (double.TryParse(XBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
            && double.TryParse(YBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
        {
            NavigateTo(x, y, 8);
        }
    }

    private async void FollowButton_Changed(object sender, RoutedEventArgs e)
    {
        if (mapReady && lastPosition is not null && FollowButton.IsChecked == true)
            await UpdateMapMarker(lastPosition, true);
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        MapView.Reload();
    }

    private void OpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        double x = lastPosition?.x ?? 8094;
        double y = lastPosition?.y ?? 11516;
        string url = $"{MapBaseUrl}?{Math.Round(x)}x{Math.Round(y)}x8&version=Build+41";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private sealed class PlayerPosition
    {
        public double x { get; set; }
        public double y { get; set; }
        public int z { get; set; }
        public long timestamp { get; set; }
    }

    private sealed class SavedMarker
    {
        public Guid id { get; set; }
        public string name { get; set; } = string.Empty;
        public double x { get; set; }
        public double y { get; set; }
        public int z { get; set; }
    }

    private sealed class SavedWaypoint
    {
        public double x { get; set; }
        public double y { get; set; }
        public int z { get; set; }
    }
}

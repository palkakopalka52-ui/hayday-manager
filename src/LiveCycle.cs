using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FarmDesk
{
    internal sealed class LiveCycle : IDisposable
    {
        private static readonly TimeSpan WheatGrowthTime = TimeSpan.FromMinutes(2);
        private readonly DesktopSurface surface;
        private readonly FarmCalibration calibration;
        private readonly FarmOptions options;
        private readonly NumberReader numbers;
        private readonly ObjectVision vision;
        private readonly CancellationToken stop;
        private readonly Action<string, Bitmap> report;
        private Point[] points;
        private DateTime nextAdvertisementUtc;
        internal DateTime NextAdvertisementUtc { get { return nextAdvertisementUtc; } }
        internal int? SiloCapacity { get; set; }
        private Bitmap lastScreen;
        private Point cameraOffset;
        private Point cameraOrigin;
        private double cameraScale = 1;
        private int reconnects;
        private bool capacityExceeded;
        private string currentStage = "Ищу ферму и грядки";
        internal string CurrentStage { get { return currentStage; } }

        public LiveCycle(DesktopSurface surface, FarmCalibration calibration, FarmOptions options,
            NumberReader numbers, ObjectVision vision, CancellationToken stop, Action<string, Bitmap> report,
            DateTime nextAdvertisementUtc = default(DateTime))
        {
            this.surface = surface;
            this.calibration = calibration;
            this.options = options;
            this.numbers = numbers;
            this.vision = vision;
            this.stop = stop;
            this.report = report;
            this.nextAdvertisementUtc = nextAdvertisementUtc;
            points = calibration.PlotPoints();
        }

        public Bitmap LastScreen()
        {
            return lastScreen == null ? null : (Bitmap)lastScreen.Clone();
        }

        public async Task<CycleResult> RunAsync(bool sellPlantedOnResume = false)
        {
            string[] missing = calibration.Missing();
            if (missing.Length != 0) throw new CycleStop("Профиль распознавания неполный. " + String.Join(", ", missing.Take(5)) + ".");
            options.Validate(points.Length);
            var timer = Stopwatch.StartNew();
            var result = new CycleResult { RemainingStock = -1 };
            await CloseFullSilo().ConfigureAwait(false);
            await CloseNewspaper().ConfigureAwait(false);
            await CloseOrders().ConfigureAwait(false);
            bool shopOpen, listingOpen;
            using (Bitmap current = Capture())
            {
                listingOpen = Matches(current, "listing") && Matches(current, "listingClose");
                shopOpen = Matches(current, "shop");
            }
            if (listingOpen) await CloseListing().ConfigureAwait(false);
            if (listingOpen || shopOpen) await ReturnToFarm().ConfigureAwait(false);

            Stage("Ищу ферму и грядки");
            await WaitForFarm().ConfigureAwait(false);
            await ClearPlotSelection().ConfigureAwait(false);
            Plot[] observed = await ObserveField().ConfigureAwait(false);
            bool alreadySown = sellPlantedOnResume && observed.All(plot => plot.State == "seeded");
            bool partialPlanting = false;
            if (!alreadySown)
            {
                if (!observed.Any(plot => plot.State == "seeded" || plot.State == "ripe"))
                {
                    result.Sown = await WorkPlots("empty", "seed", "Посев пшеницы").ConfigureAwait(false);
                    if (result.Sown > 0)
                    {
                        Stage("Жду созревания");
                        await Task.Delay(WheatGrowthTime, stop).ConfigureAwait(false);
                    }
                }

                Plot[] ready = await WaitForRipe().ConfigureAwait(false);
                int ripeCount = ready.Count(plot => plot.State == "ripe");
                if (ripeCount == 0)
                {
                    Stage("Жду повторной попытки посева");
                    await Task.Delay(TimeSpan.FromSeconds(options.WaitIntervalSeconds), stop).ConfigureAwait(false);
                    return FinishCycle(result, timer, "Цикл завершён · грядки пустые");
                }
                await HarvestAndReplant(result, ripeCount, ready.Count(plot => plot.State == "empty")).ConfigureAwait(false);
                observed = await ObserveField().ConfigureAwait(false);
                partialPlanting = observed.Any(plot => plot.State != "seeded");
                if (!observed.Any(plot => plot.State == "seeded"))
                    return FinishCycle(result, timer, "Цикл завершён · частичный посев");
            }

            await OpenShop().ConfigureAwait(false);
            result.RemainingStock = -1;
            bool shelfFull = false;
            while (result.RemainingStock != 0)
            {
                Point? slot = await OpenListing(result, false).ConfigureAwait(false);
                if (!slot.HasValue) { shelfFull = true; break; }
                int sold = await PublishWheat(result, slot.Value, partialPlanting ? options.Reserve : 0).ConfigureAwait(false);
                if (sold != 0) continue;
                await CloseListing().ConfigureAwait(false);
                break;
            }
            string status = shelfFull ? "Цикл завершён · киоск заполнен" : "Цикл завершён";
            if (partialPlanting) status += " · частичный посев";
            return FinishCycle(result, timer, status);
        }

        private static CycleResult FinishCycle(CycleResult result, Stopwatch timer, string status)
        {
            result.Duration = timer.Elapsed;
            result.FinalStatus = status;
            return result;
        }

        internal async Task<bool> InspectInitialFieldAsync(bool shared, Func<Point, Task> zoomOut, bool automatic)
        {
            Stage(automatic ? "Ищу все видимые грядки" : shared ? "Проверяю поле по киоску" : "Проверяю состояние поля");
            await CloseOrders().ConfigureAwait(false);
            bool listingOpen, shopOpen;
            using (Bitmap current = Capture())
            {
                listingOpen = Matches(current, "listing") && Matches(current, "listingClose");
                shopOpen = Matches(current, "shop");
            }
            if (listingOpen) await CloseListing().ConfigureAwait(false);
            if (listingOpen || shopOpen) await ReturnToFarm(false).ConfigureAwait(false);
            await WaitForFarm(false, false).ConfigureAwait(false);
            if (automatic)
            {
                await ClearPlotSelection(allowUnmappedGround: true).ConfigureAwait(false);
                return await InspectAutomaticField(zoomOut).ConfigureAwait(false);
            }
            int confirmed = 0;
            int matchingScaleFrames = 0;
            int attempts = shared ? 12 : 4;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                using (Bitmap frame = Capture())
                {
                    if (!IsFarmScreen(frame)) throw new CycleStop("Покажи поле и киоск на экране фермы.");
                    CheckObstacles(frame);
                    Plot[] observed = shared ? ReadSharedField(frame) : ReadPlots(frame);
                    confirmed = observed == null ? 0 : observed.Count(plot => plot.State != null);
                    if (confirmed == points.Length && points.Length != 0)
                    {
                        Stage(String.Format("Поле проверено · {0} из {0} грядок", confirmed));
                        return observed.All(plot => plot.State == "empty");
                    }
                    matchingScaleFrames = observed == null ? 0 : matchingScaleFrames + 1;
                }
                if (attempt + 1 == attempts || (shared && matchingScaleFrames >= 3)) break;
                if (shared && matchingScaleFrames == 0)
                {
                    if (zoomOut == null)
                        throw new CycleStop("Включи управление масштабом Hay Day в BlueStacks или выставь масштаб общего шаблона вручную.");
                    Point? ground;
                    using (Bitmap frame = Capture()) ground = FindClearGround(frame, forZoom: true);
                    if (!ground.HasValue) break;
                    await zoomOut(ground.Value).ConfigureAwait(false);
                }
                else await Task.Delay(350, stop).ConfigureAwait(false);
            }
            string hint = shared ? " Покажи киоск и весь участок, как на общем шаблоне." : "";
            throw new CycleStop(String.Format("Подтверждено {0} из {1} грядок.{2}", confirmed, points.Length, hint));
        }

        private async Task<bool> InspectAutomaticField(Func<Point, Task> zoomOut)
        {
            int zoomSteps = zoomOut == null ? 0 : 6;
            DetectedField reference = null;
            int matchingFrames = 0, requiredFrames = 2, misses = 0;
            bool empty = false, confirmed = false;
            Func<Bitmap, bool> confirm = frame =>
            {
                DetectedField layout = IsFarmScreen(frame) ? vision.FindField(frame, stop) : null;
                if (layout == null)
                {
                    if (++misses >= 2) reference = null;
                    return false;
                }
                misses = 0;
                if (!MatchesFieldLayout(reference, layout))
                {
                    reference = layout;
                    matchingFrames = 0;
                    requiredFrames = 2;
                }
                matchingFrames++;
                int framesForLayout = layout.RecoveredCorner || layout.Confidence < 830 ? 4 : layout.Confidence < 850 ? 3 : 2;
                requiredFrames = Math.Max(requiredFrames, framesForLayout);
                return matchingFrames >= requiredFrames && TryApplyDetectedField(frame, layout, requiredFrames, out empty);
            };

            for (int step = 0; step < zoomSteps; step++)
            {
                bool canZoom = true;
                for (int check = 0; check < 4; check++)
                {
                    using (Bitmap frame = Capture())
                    {
                        CheckObstacles(frame);
                        canZoom = IsFarmScreen(frame);
                        if (!canZoom) break;
                        confirmed = confirm(frame);
                        if (confirmed || reference == null) break;
                    }
                    await Task.Delay(260, stop).ConfigureAwait(false);
                }
                if (confirmed || !canZoom) break;
                Point? ground;
                using (Bitmap frame = Capture())
                    ground = IsFarmScreen(frame) ? FindClearGround(frame, forZoom: true) : null;
                if (!ground.HasValue) break;
                reference = null;
                misses = 0;
                Stage("Отдаляю камеру");
                await zoomOut(ground.Value).ConfigureAwait(false);
                Stage("Ищу все видимые грядки");
            }
            if (!confirmed)
                await WaitForRecognition(confirm, "Жду подтверждения поля · покажи участок и киоск",
                    TimeSpan.FromSeconds(15), "Не удалось подтвердить грядки. Покажи весь участок и киоск, закрой игровые меню и нажми «Старт».").ConfigureAwait(false);
            Stage(String.Format("Поле проверено · {0} грядок", points.Length));
            return empty;
        }

        private static bool MatchesFieldLayout(DetectedField reference, DetectedField layout)
        {
            return reference != null && layout.Plots.Length == reference.Plots.Length &&
                Math.Abs(layout.Kiosk.X - reference.Kiosk.X) <= 4 && Math.Abs(layout.Kiosk.Y - reference.Kiosk.Y) <= 4 &&
                Math.Abs(layout.Kiosk.Width - reference.Kiosk.Width) <= 2 &&
                layout.Plots.Zip(reference.Plots, (point, first) =>
                    Math.Abs(point.X - first.X) + Math.Abs(point.Y - first.Y) <= 4).All(close => close);
        }

        private bool TryApplyDetectedField(Bitmap bitmap, DetectedField layout, int requiredFrames, out bool empty)
        {
            empty = false;
            if (!IsFarmScreen(bitmap)) return false;
            Rectangle reference = ScreenVision.Base(bitmap, Marker("stall"));
            if (layout.Plots.Length == 0 || reference.Width <= 0) return false;

            calibration.FieldTemplateScale = layout.Kiosk.Width / (double)reference.Width;
            points = layout.Plots;
            cameraOffset = Point.Empty;
            cameraScale = 1;
            cameraOrigin = ScreenVision.Center(layout.Kiosk);
            Plot[] observed = ReadPlotsAt(bitmap, Point.Empty);
            if (!FieldRecognized(observed)) return false;
            if (requiredFrames > 2)
            {
                Plot[] templates = ReadPlotsAt(bitmap, Point.Empty, false);
                if (templates.Count(plot => plot.State != null) * 2 < points.Length) return false;
                int verified = observed.Count(plot => templates[plot.Index].State != null ||
                    ((plot.State == "ripe" || plot.State == "empty") && ReadCropColor(bitmap, points[plot.Index]) == plot.State));
                int minimumVerified = requiredFrames == 4 ? points.Length : MinimumKnownPlots(points.Length);
                if (verified < minimumVerified) return false;
            }

            VisualMarker kiosk = ScreenVision.Make(bitmap, layout.Kiosk);
            calibration.Markers["stall"] = kiosk;
            calibration.Markers["anchor"] = kiosk;
            calibration.Plots = points.Select(point => VisualRegion.FromRectangle(
                new Rectangle(point.X - 2, point.Y - 2, 4, 4), bitmap.Width, bitmap.Height)).ToList();
            options.Reserve = Math.Max(options.Reserve, points.Length);
            empty = observed.All(plot => plot.State == null || plot.State == "empty");
            return true;
        }

        private Plot[] ReadSharedField(Bitmap bitmap)
        {
            VisualMarker stall = Marker("stall");
            Rectangle expected = ScreenVision.Base(bitmap, stall);
            Rectangle? found = ScreenVision.Locate(bitmap, stall, expected, Math.Max(bitmap.Width, bitmap.Height), 19);
            if (!found.HasValue) return null;

            cameraOrigin = ScreenVision.Center(expected);
            cameraScale = 1;
            Point center = ScreenVision.Center(found.Value);
            Point offset = new Point(center.X - cameraOrigin.X, center.Y - cameraOrigin.Y);
            Rectangle bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            if (points.Any(point => !bounds.Contains(Transform(point, offset)))) return null;
            cameraOffset = offset;
            Plot[] templated = ReadPlotsAt(bitmap, offset, false);
            if (templated.Count(plot => plot.State != null) * 3 < points.Length * 2) return templated;
            return ReadPlotsAt(bitmap, offset);
        }

        private async Task WaitForFarm(bool locateCamera = true, bool allowReconnect = true)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed.TotalSeconds < 60)
            {
                using (Bitmap bitmap = Capture())
                {
                    if (IsFarmScreen(bitmap))
                    {
                        if (!locateCamera) return;
                        try { FindOffset(bitmap); return; }
                        catch (CameraNotFound) { }
                        if (timer.Elapsed.TotalSeconds > 10)
                        {
                            await WaitForRecognition(frame =>
                            {
                                if (!IsFarmScreen(frame)) return false;
                                FindOffset(frame);
                                return true;
                            }, "Жду, пока ориентир поля станет виден").ConfigureAwait(false);
                            return;
                        }
                    }
                    else if (Matches(bitmap, "offline"))
                    {
                        if (!allowReconnect) throw new CycleStop("Потеряно соединение. Вернись на ферму перед стартом.");
                        await Reconnect(bitmap).ConfigureAwait(false);
                    }
                    else if (timer.Elapsed.TotalSeconds > 8 && !Matches(bitmap, "loading"))
                        throw new CycleStop("Неизвестный экран при загрузке фермы.");
                }
                await Task.Delay(800, stop).ConfigureAwait(false);
            }
            throw new CycleStop("Игровой экран не распознан за минуту.");
        }

        private async Task<Plot[]> ObserveField()
        {
            Plot[] visible = null;
            await WaitForRecognition(frame =>
            {
                Plot[] plots = ReadPlots(frame);
                if (!FieldRecognized(plots)) return false;
                visible = plots;
                return true;
            }, "Жду, пока грядки станут видны").ConfigureAwait(false);
            return visible;
        }

        private bool FieldRecognized(Plot[] plots)
        {
            return plots.Count(plot => plot.State != null) >= MinimumKnownPlots(points.Length);
        }

        private static int MinimumKnownPlots(int total)
        {
            return total >= 10 ? total - Math.Max(2, total / 10) : total;
        }

        internal static bool CanFinishWaiting(int total, int known, int growing, int ripe, bool growthTimeElapsed)
        {
            return known >= MinimumKnownPlots(total) && (growing == 0 || (growthTimeElapsed && ripe > 0));
        }

        private async Task<Plot[]> WaitForRipe()
        {
            Stage("Жду созревания");
            var timer = Stopwatch.StartNew();
            bool paused = false;
            bool waitingForField = false;
            int clearAttempts = 0;
            TimeSpan checkInterval = TimeSpan.FromSeconds(options.WaitIntervalSeconds);
            TimeSpan nextClearAttempt = checkInterval;
            int usableFrames = 0;
            const string waiting = "Жду подтверждения созревания · проверь видимость поля";
            while (true)
            {
                if (!surface.IsForeground())
                {
                    surface.ClientBounds();
                    if (!paused)
                    {
                        Stage("Жду возврата в BlueStacks");
                        timer.Stop();
                        usableFrames = 0;
                        paused = true;
                    }
                    await Task.Delay(500, stop).ConfigureAwait(false);
                    continue;
                }
                if (paused)
                {
                    Stage(waitingForField ? waiting : "Жду созревания");
                    timer.Start();
                    paused = false;
                }
                using (Bitmap bitmap = Capture())
                {
                    if (Matches(bitmap, "offline"))
                    {
                        await Reconnect(bitmap).ConfigureAwait(false);
                        await WaitForFarm().ConfigureAwait(false);
                        usableFrames = 0;
                    }
                    else
                    {
                        Plot[] visible = null;
                        try { visible = ReadPlots(bitmap); }
                        catch (CameraNotFound) { }
                        int known = visible == null ? 0 : visible.Count(plot => plot.State != null);
                        int growing = visible == null ? 0 : visible.Count(plot => plot.State == "seeded");
                        int ripe = visible == null ? 0 : visible.Count(plot => plot.State == "ripe");
                        bool usable = visible != null && CanFinishWaiting(points.Length, known, growing, ripe,
                            timer.Elapsed >= WheatGrowthTime);
                        usableFrames = usable ? usableFrames + 1 : 0;
                        if (usable && (usableFrames >= 2 || (known == points.Length && growing == 0)))
                            return visible;
                        if (!waitingForField && timer.Elapsed.TotalMinutes >= 8)
                        {
                            Stage(waiting, bitmap);
                            waitingForField = true;
                        }
                        if (!usable && (ripe > 0 || known < MinimumKnownPlots(points.Length)) &&
                            !waitingForField && clearAttempts < 2 && timer.Elapsed >= nextClearAttempt)
                        {
                            await ClearPlotSelection().ConfigureAwait(false);
                            clearAttempts++;
                            nextClearAttempt = timer.Elapsed + TimeSpan.FromSeconds(20);
                        }
                    }
                }
                await Task.Delay(checkInterval, stop).ConfigureAwait(false);
            }
        }

        private async Task<int> WorkPlots(string state, string tool, string operation, int limit = Int32.MaxValue,
            HashSet<int> visited = null)
        {
            var visible = new Plot[points.Length];
            int samples = 0;
            await WaitForRecognition(marked =>
            {
                foreach (Plot plot in ReadPlots(marked))
                    if (plot.State != null) visible[plot.Index] = plot;
                samples++;
                if (visible.All(plot => plot != null)) return true;
                return points.Length >= 10 && visible.Count(plot => plot != null) >= MinimumKnownPlots(points.Length)
                    && (visible.Any(plot => plot != null && plot.State == state) || (state == "empty" && samples >= 5));
            }, "Жду видимые грядки для прохода").ConfigureAwait(false);
            Plot[] candidates = visible.Where(plot => plot != null && plot.State == state &&
                (visited == null || !visited.Contains(plot.Index))).ToArray();
            Plot[] initial = candidates.Take(limit).ToArray();
            if (initial.Length == 0) return 0;
            Stage(operation);
            Point? target = null;
            await WaitForRecognition(frame =>
            {
                if (!IsFarmScreen(frame)) return false;
                Point offset = FindOffset(frame);
                Plot[] current = ReadPlotsAt(frame, offset);
                if (!FieldRecognized(current)) return false;
                initial = initial.Where(plot => current[plot.Index].State == state).ToArray();
                if (initial.Length == 0) return true;
                Point point = PlotPoint(frame, initial[0].Index, offset);
                if (LocateTool(frame, tool, point).HasValue) return true;
                target = AimPlot(frame, state, point);
                return target.HasValue;
            }, "Жду видимую грядку для выбора инструмента").ConfigureAwait(false);
            if (initial.Length == 0) return 0;
            if (target.HasValue) await Tap(target.Value).ConfigureAwait(false);
            int first = initial[0].Index;
            bool sowing = tool == "seed";
            bool alreadyEmpty = false;
            bool toolFound = await WaitFor(marked =>
            {
                Point point = PlotPoint(marked, first, FindOffset(marked));
                if (LocateTool(marked, tool, point).HasValue) return true;
                alreadyEmpty = visited != null && LocateTool(marked, "seed", point).HasValue;
                return alreadyEmpty;
            },
                "Инструмент грядки не распознан. Проверь точку его захвата.", allowTimeout: true).ConfigureAwait(false);
            if (!toolFound)
            {
                await ClearPlotSelection().ConfigureAwait(false);
                await ObserveField().ConfigureAwait(false);
                return 0;
            }
            if (alreadyEmpty)
            {
                visited.Add(first);
                await ClearPlotSelection().ConfigureAwait(false);
                return 0;
            }

            Point[] route = null;
            await WaitForRecognition(bitmap =>
            {
                if (!IsFarmScreen(bitmap)) return false;
                var marker = Marker(tool);
                Rectangle expectedGrip = ScreenVision.Base(bitmap, marker);
                Point cameraOffset = FindOffset(bitmap);
                Rectangle? grip = LocateTool(bitmap, tool, PlotPoint(bitmap, first, cameraOffset));
                if (!grip.HasValue) return true;
                var popupOffset = new Point(grip.Value.X - expectedGrip.X, grip.Value.Y - expectedGrip.Y);
                if (sowing && calibration.Counters.ContainsKey("seedStock"))
                {
                    int stock = ReadNumber(bitmap, "seedStock", popupOffset);
                    if (stock == 0) return true;
                    initial = initial.Take(stock).ToArray();
                }
                var targets = initial.Select(plot => new
                {
                    Plot = plot,
                    Point = AimPlot(bitmap, state, PlotPoint(bitmap, plot.Index, cameraOffset))
                }).Where(targetPoint => targetPoint.Point.HasValue).ToArray();
                if (targets.Length == 0) return true;

                initial = targets.Select(targetPoint => targetPoint.Plot).ToArray();
                route = new[] { ScreenVision.Center(grip.Value) }
                    .Concat(targets.Select(targetPoint => targetPoint.Point.Value)).ToArray();
                return true;
            }, "Жду видимый участок для жеста").ConfigureAwait(false);
            if (route == null) return 0;
            await surface.DragAsync(calibration.Viewport, route, stop).ConfigureAwait(false);
            await CloseNewspaper().ConfigureAwait(false);
            await CloseOrders().ConfigureAwait(false);
            if (tool == "sickle")
            {
                await Task.Delay(240, stop).ConfigureAwait(false);
                capacityExceeded = await CloseFullSilo().ConfigureAwait(false);
            }
            await ClearPlotSelection().ConfigureAwait(false);
            using (Bitmap frame = Capture())
            {
                Plot[] after;
                try { after = ReadPlots(frame); }
                catch (CameraNotFound) { return 0; }
                string expected = sowing ? "seeded" : "empty";
                int changed = 0;
                foreach (Plot plot in candidates)
                {
                    string current = after[plot.Index].State;
                    if (current != expected && !(sowing && current == "ripe")) continue;
                    if (visited != null) visited.Add(plot.Index);
                    changed++;
                }
                return changed;
            }
        }

        private async Task<bool> CloseFullSilo()
        {
            using (Bitmap frame = Capture())
                if (!Matches(frame, "full")) return false;
            await TapMark("fullClose").ConfigureAwait(false);
            await WaitFor(IsFarmScreen, "После закрытия силоса ферма не видна.").ConfigureAwait(false);
            return true;
        }

        private async Task CloseNewspaper()
        {
            using (Bitmap frame = Capture())
                if (!Matches(frame, "newspaper") || !Matches(frame, "newspaperClose")) return;
            await TapMark("newspaperClose").ConfigureAwait(false);
            await WaitFor(IsFarmScreen, "После закрытия газеты ферма не видна.").ConfigureAwait(false);
        }

        private async Task CloseOrders()
        {
            using (Bitmap frame = Capture())
                if (!IsOrdersScreen(frame)) return;
            await CloseCounterPanel("orders", "ordersClose", "Жду крестик окна заказов").ConfigureAwait(false);
            await WaitForRecognition(IsFarmScreen, "Жду возвращения на ферму после закрытия заказов").ConfigureAwait(false);
        }

        private bool IsOrdersScreen(Bitmap frame)
        {
            return Matches(frame, "orders") && Matches(frame, "ordersClose");
        }

        private Point? AimPlot(Bitmap image, string state, Point point)
        {
            VisualMarker tile = Marker(state);
            Rectangle expected = ScaleAroundCenter(ScreenVision.At(image, tile, point), FieldTemplateScale());
            if (ScreenVision.Distance(image, tile, expected) <= 20) return point;
            if (state == "empty")
            {
                var left = new Point(point.X - 8, point.Y + 3);
                if (ReadCropColor(image, left) == "empty") return left;
            }
            Rectangle? detected = ScreenVision.Locate(image, tile, expected, 12, 24);
            if (detected.HasValue) return ScreenVision.Center(detected.Value);
            return ReadCropColor(image, point) == state ? (Point?)point : null;
        }

        private async Task ClearPlotSelection(bool allowUnmappedGround = false)
        {
            VisualMarker marker = Marker("clearSelection");
            bool automatic = allowUnmappedGround || calibration.FieldTemplateScale > 0;
            if (marker == null && !automatic) return;
            await Task.Delay(280, stop).ConfigureAwait(false);
            Point? target = null;
            using (Bitmap frame = Capture())
            {
                if (Matches(frame, "full")) return;
                CheckObstacles(frame);
                if (!IsFarmScreen(frame) || !HasPlotMenu(frame)) return;
                if (marker != null)
                {
                    try
                    {
                        Rectangle ground = Transform(ScreenVision.Base(frame, marker), FindOffset(frame));
                        Rectangle? match = ScreenVision.Locate(frame, marker, ground, 5, 18);
                        if (match.HasValue) target = ScreenVision.Center(match.Value);
                    }
                    catch (CameraNotFound) { }
                }
                if (!target.HasValue && automatic) target = FindClearGround(frame);
            }
            if (!target.HasValue) return;
            await Tap(target.Value).ConfigureAwait(false);
            await CloseNewspaper().ConfigureAwait(false);
        }

        private bool HasPlotMenu(Bitmap frame)
        {
            VisualMarker timer = Marker("cropTimer");
            if (timer != null && ScreenVision.Locate(frame, timer, ScreenVision.Base(frame, timer), 255, 13).HasValue)
                return true;
            var area = Rectangle.FromLTRB(frame.Width / 15, frame.Height / 9, frame.Width * 14 / 15, frame.Height * 8 / 9);
            return vision.FindSprite(frame, "sickle", area, stop).HasValue || vision.FindSprite(frame, "seed", area, stop).HasValue;
        }

        internal static Point? FindClearGround(Bitmap frame, bool forZoom = false)
        {
            Point? best = null;
            int bestSpread = forZoom ? 145 : 55;
            for (int y = frame.Height / 6; y < frame.Height * 3 / 4; y += 12)
                for (int x = frame.Width / 7; x < frame.Width * 6 / 7; x += 12)
                {
                    var candidate = new Point(x, y);
                    int spread = ClearGroundSpread(frame, candidate, forZoom);
                    if (spread >= bestSpread) continue;
                    best = candidate;
                    bestSpread = spread;
                }
            return best;
        }

        private static int ClearGroundSpread(Bitmap frame, Point point, bool forZoom)
        {
            int minRed = 255, minGreen = 255, minBlue = 255;
            int maxRed = 0, maxGreen = 0, maxBlue = 0;
            int radius = forZoom ? 24 : 15;
            int step = forZoom ? 6 : 3;
            for (int y = point.Y - radius; y <= point.Y + radius; y += step)
                for (int x = point.X - radius; x <= point.X + radius; x += step)
                {
                    Color pixel = frame.GetPixel(x, y);
                    if (forZoom && (pixel.G < 105 || pixel.G - pixel.R < 8 || pixel.G - pixel.B < 40))
                        return Int32.MaxValue;
                    if (pixel.R < 50 || pixel.R > 160 || pixel.G < 105 || pixel.G - pixel.R < 24 || pixel.G - pixel.B < 54)
                        return Int32.MaxValue;
                    minRed = Math.Min(minRed, pixel.R);
                    minGreen = Math.Min(minGreen, pixel.G);
                    minBlue = Math.Min(minBlue, pixel.B);
                    maxRed = Math.Max(maxRed, pixel.R);
                    maxGreen = Math.Max(maxGreen, pixel.G);
                    maxBlue = Math.Max(maxBlue, pixel.B);
                }
            return maxRed - minRed + maxGreen - minGreen + maxBlue - minBlue;
        }

        private async Task OpenShop()
        {
            Stage("Открываю придорожный киоск");
            Point storefront;
            Point boothOffset;
            using (Bitmap bitmap = Capture())
            {
                Point offset = FindOffset(bitmap);
                VisualMarker stall = Marker("stall");
                Rectangle reference = ScreenVision.Base(bitmap, stall);
                Rectangle target = Transform(reference, offset);
                Rectangle nearby = new Rectangle(ScreenVision.Center(target).X - reference.Width / 2,
                    ScreenVision.Center(target).Y - reference.Height / 2, reference.Width, reference.Height);
                Rectangle? detected = vision.Find(bitmap, stall, nearby, 65, stop, "stall")
                    ?? ScreenVision.Locate(bitmap, stall, target, 65, 19)
                    ?? ScreenVision.Locate(bitmap, stall, nearby, 65, 19)
                    ?? ScreenVision.Locate(bitmap, stall, nearby, 10, 33);
                if (!detected.HasValue)
                    throw new CycleStop("Киоск потерян из вида.");
                storefront = ScreenVision.Center(detected.Value);
                Point origin = ScreenVision.Center(Transform(reference, Point.Empty));
                boothOffset = new Point(storefront.X - origin.X, storefront.Y - origin.Y);
            }
            await Tap(storefront).ConfigureAwait(false);
            await WaitForRecognition(frame => Matches(frame, "shop"), "Жду открытия киоска").ConfigureAwait(false);
            cameraOffset = boothOffset;
        }

        private async Task<Point?> OpenListing(CycleResult result, bool waitForSlot)
        {
            var timer = Stopwatch.StartNew();
            do
            {
                Point? free = await CollectAndFindFree(result).ConfigureAwait(false);
                if (free.HasValue)
                {
                    await Tap(free.Value).ConfigureAwait(false);
                    await SelectSiloTab().ConfigureAwait(false);
                    return free.Value;
                }
                if (!waitForSlot) return null;
                Stage("Жду свободную ячейку киоска");
                await Task.Delay(TimeSpan.FromSeconds(options.WaitIntervalSeconds), stop).ConfigureAwait(false);
            } while (timer.Elapsed.TotalMinutes < 3);
            throw new CycleStop("За три минуты не появилось распознанных свободных ячеек киоска.");
        }

        private async Task SelectSiloTab()
        {
            Stage("Проверяю вкладку киоска");
            Rectangle? button = null;
            await WaitForRecognition(frame =>
            {
                if (!Matches(frame, "listing")) return false;
                if (MatchesStorageTitle(frame, "siloLabel")) return true;
                if (!MatchesStorageTitle(frame, "barnLabel")) return false;
                VisualMarker tab = Marker("siloTab");
                button = tab == null ? null : ScreenVision.Locate(frame, tab, ScreenVision.Base(frame, tab), 2, 17);
                return button.HasValue;
            }, "Жду подтверждения вкладки киоска").ConfigureAwait(false);
            if (!button.HasValue) return;

            Stage("Открываю силос");
            await Tap(ScreenVision.Center(button.Value)).ConfigureAwait(false);
            await WaitForRecognition(frame => Matches(frame, "listing") && MatchesStorageTitle(frame, "siloLabel"),
                "Жду открытия силоса").ConfigureAwait(false);
        }

        private bool MatchesStorageTitle(Bitmap frame, string key)
        {
            VisualMarker title = Marker(key);
            if (title == null) return false;
            Rectangle area = ScreenVision.Base(frame, title);
            const int threshold = 12;
            if (ScreenVision.Distance(frame, title, area) <= threshold) return true;

            // The game centers the title together with the changing item counter.
            int radius = frame.Width / 24;
            area.Offset(-radius, 0);
            for (int offset = -radius; offset <= radius; offset++, area.X++)
                if (ScreenVision.Distance(frame, title, area) <= threshold) return true;
            return false;
        }

        private async Task ReturnToFarm(bool locateCamera = true)
        {
            await CloseCounterPanel("shop", "shopClose", "Жду крестик киоска").ConfigureAwait(false);
            await WaitForFarm(locateCamera).ConfigureAwait(false);
        }

        private async Task HarvestAndReplant(CycleResult result, int remaining, int emptyBeforeHarvest)
        {
            const int wheatPerPlot = 2;
            var visited = new HashSet<int>();
            bool readSilo = Marker("shopClose") != null && Marker("listingClose") != null &&
                calibration.Counters.ContainsKey("silo");
            int free = readSilo ? 0 : remaining * wheatPerPlot;
            while (remaining > 0)
            {
                if (free < wheatPerPlot)
                    free = await HarvestSpace(result, remaining * wheatPerPlot).ConfigureAwait(false);
                if (free < wheatPerPlot) throw new CycleStop("В силосе нет места для урожая при заданном запасе семян.");
                capacityExceeded = false;
                int planned = Math.Min(remaining, free / wheatPerPlot);
                int count = await HarvestBatch(planned, visited).ConfigureAwait(false);
                bool wasFull = capacityExceeded;
                if (wasFull) SiloCapacity = null;
                capacityExceeded = false;
                result.Harvested += count;
                remaining = Math.Max(0, remaining - count);

                int planted = 0;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    int next = await WorkPlots("empty", "seed", "Повторный посев").ConfigureAwait(false);
                    if (next == 0) break;
                    planted += next;
                }
                result.Replanted += planted;

                if (count < planned)
                {
                    if (count == 0 && planted == 0)
                        await Task.Delay(TimeSpan.FromSeconds(options.WaitIntervalSeconds), stop).ConfigureAwait(false);
                    break;
                }

                bool uncertainCapacity = planted != count + emptyBeforeHarvest;
                emptyBeforeHarvest = 0;
                free = wasFull || uncertainCapacity ? 0 : free - count * wheatPerPlot + planted;
            }
        }

        private async Task<int> HarvestBatch(int limit, HashSet<int> visited)
        {
            try
            {
                return await WorkPlots("ripe", "sickle", "Сбор урожая", limit, visited).ConfigureAwait(false);
            }
            catch (SiloFull) { }
            capacityExceeded = await CloseFullSilo().ConfigureAwait(false);
            if (!capacityExceeded) throw new SiloFull();
            return 0;
        }

        private async Task<int> HarvestSpace(CycleResult result, int required)
        {
            await OpenShop().ConfigureAwait(false);
            Point? slot = await OpenListing(result, true).ConfigureAwait(false);
            Stage(SiloCapacity.HasValue ? "Проверяю запас пшеницы" : "Считываю вместимость силоса");
            int free;
            int? wheatStock;
            using (Bitmap bitmap = Capture())
            {
                if (!Matches(bitmap, "listing") || !MatchesStorageTitle(bitmap, "siloLabel"))
                    throw new CycleStop("Силос не виден при проверке заполненности.");
                free = ReadHarvestFreeSpace(bitmap, out wheatStock);
            }
            while (true)
            {
                if (free >= required) { await CloseListing().ConfigureAwait(false); break; }
                Stage("Освобождаю место в силосе для урожая");
                int sold = await PublishWheat(result, slot.Value, options.Reserve, wheatStock).ConfigureAwait(false);
                if (sold == 0) { await CloseListing().ConfigureAwait(false); break; }
                free += sold;
                if (free >= required) break;
                slot = await OpenListing(result, free < 2).ConfigureAwait(false);
                if (!slot.HasValue) break;
                wheatStock = result.RemainingStock;
            }
            await ReturnToFarm().ConfigureAwait(false);
            return free;
        }

        private int ReadHarvestFreeSpace(Bitmap bitmap, out int? wheatStock)
        {
            wheatStock = null;
            if (SiloCapacity.HasValue)
            {
                try
                {
                    int stock = ReadWheatStock(bitmap);
                    if (stock <= SiloCapacity.Value)
                    {
                        wheatStock = stock;
                        return SiloCapacity.Value - stock;
                    }
                }
                catch (CycleStop) { }
            }

            Tuple<int, int> capacity = numbers.ReadCapacity(bitmap, calibration.Counters["silo"], stop);
            SiloCapacity = capacity.Item2;
            if (capacity.Item1 == 0) wheatStock = 0;
            return capacity.Item2 - capacity.Item1;
        }

        private async Task CloseListing()
        {
            await CloseCounterPanel("listing", "listingClose", "Жду крестик формы продажи").ConfigureAwait(false);
            await WaitForRecognition(frame => Matches(frame, "shop"), "Жду возврата в киоск").ConfigureAwait(false);
        }

        private async Task CloseCounterPanel(string panel, string key, string waiting)
        {
            VisualMarker marker = Marker(key);
            if (marker == null) throw new CycleStop("Не настроена кнопка. " + key);
            Point target = Point.Empty;
            await WaitForRecognition(frame =>
            {
                if (!Matches(frame, panel)) return false;
                Rectangle? button = ScreenVision.Locate(frame, marker, ScreenVision.Base(frame, marker), 6, 17);
                if (!button.HasValue) return false;
                target = ScreenVision.Center(button.Value);
                return true;
            }, waiting).ConfigureAwait(false);
            await Tap(target).ConfigureAwait(false);
        }

        private Rectangle? FindInventoryWheat(Bitmap bitmap)
        {
            VisualMarker marker = Marker("wheat");
            Rectangle expected = ScreenVision.Base(bitmap, marker);
            return ScreenVision.Locate(bitmap, marker, expected, 6, 17)
                ?? vision.FindSprite(bitmap, "wheat", Rectangle.Inflate(expected, 18, 18), stop)
                ?? vision.Find(bitmap, marker, expected, 12, stop);
        }

        private int ReadWheatStock(Bitmap bitmap, Rectangle? found = null)
        {
            Rectangle? wheat = found ?? FindInventoryWheat(bitmap);
            if (!wheat.HasValue) throw new CycleStop("Пшеница в силосе не найдена.");
            Point expected = ScreenVision.Center(ScreenVision.Base(bitmap, Marker("wheat")));
            Point center = ScreenVision.Center(wheat.Value);
            return ReadNumber(bitmap, "stock", new Point(center.X - expected.X, center.Y - expected.Y));
        }

        private async Task<int> PublishWheat(CycleResult result, Point slot, int reserve, int? wheatStock = null)
        {
            if (wheatStock.HasValue && wheatStock.Value <= reserve)
            {
                result.RemainingStock = wheatStock.Value;
                return 0;
            }
            Stage("Настраиваю партию и цену");
            using (Bitmap frame = Capture())
            {
                if (!Matches(frame, "listing")) throw new CycleStop("Форма продажи не распознана.");
                surface.MovePointer(calibration.Viewport, new Point(443, 350));
            }
            await Task.Delay(260, stop).ConfigureAwait(false);
            Rectangle wheat;
            using (Bitmap bitmap = Capture())
            {
                if (!Matches(bitmap, "listing")) throw new CycleStop("Форма продажи не распознана.");
                Rectangle? found = FindInventoryWheat(bitmap);
                if (!found.HasValue) throw new CycleStop("Пшеница в силосе не найдена.");
                wheat = found.Value;
                await Tap(ScreenVision.Center(wheat)).ConfigureAwait(false);
            }
            await WaitFor(marked => Matches(marked, "listing") && WheatSelected(marked) && Matches(marked, "coins"),
                "Не подтверждена выбранная пшеница или цена в монетах.").ConfigureAwait(false);
            int amount;
            using (Bitmap bitmap = Capture())
            {
                int stock = wheatStock ?? ReadWheatStock(bitmap, wheat);
                amount = Math.Min(options.Batch, stock - reserve);
                if (amount < 1)
                {
                    if (Marker("listingClose") == null) throw new CycleStop("Пшеница нужна для следующего посева.");
                    result.RemainingStock = stock;
                    return 0;
                }
            }
            await SetNumber("amount", "amountDown", "amountUp", amount).ConfigureAwait(false);
            await SetPrice(options.Price).ConfigureAwait(false);
            bool advertised = await ChooseAdvertisement().ConfigureAwait(false);

            Point submit = Point.Empty;
            await WaitFor(bitmap =>
            {
                RequireListing(bitmap);
                if (!Matches(bitmap, "submit")
                    || (advertised ? !AdvertisementIsEnabled(bitmap) || !AdvertisementIsFree(bitmap) : !AdvertisementIsOff(bitmap)))
                    return false;
                int remaining = ReadWheatStock(bitmap, wheat) - amount;
                if (remaining < reserve || ReadNumber(bitmap, "amount") != amount || ReadNumber(bitmap, "price") != options.Price)
                    return false;
                result.RemainingStock = remaining;
                submit = ScreenVision.Center(ScreenVision.Base(bitmap, Marker("submit")));
                return true;
            }, "Кнопка выставления или параметры партии закрыты либо не подтвердились.", 55).ConfigureAwait(false);
            Stage("Выставляю пшеницу за монеты");
            await Tap(submit).ConfigureAwait(false);
            int confirmed = 0;
            await WaitForRecognition(marked =>
            {
                if (!CounterSlotsVisible(marked)) { confirmed = 0; return false; }
                bool occupied = Marker("occupied") == null
                    ? !SlotMatches(marked, "free", slot)
                    : SlotMatches(marked, "occupied", slot) || vision.FindSoldSlots(marked, new[] { slot }, stop).Length != 0;
                if (occupied) return ++confirmed >= 2;
                confirmed = 0;
                return false;
            }, "Жду подтверждения выставленной партии").ConfigureAwait(false);
            result.Listed += amount;
            result.Listings++;
            result.Advertised |= advertised;
            if (advertised) nextAdvertisementUtc = DateTime.UtcNow.AddMinutes(5);
            return amount;
        }

        private async Task<Point?> CollectAndFindFree(CycleResult result)
        {
            Point[] slots = calibration.Slots.Select(slot =>
                ScreenVision.Center(slot.ToRectangle(DesktopSurface.FrameWidth, DesktopSurface.FrameHeight))).ToArray();
            while (true)
            {
                Point? soldSlot = null;
                Point? freeSlot = null;
                await WaitForRecognition(frame =>
                {
                    if (!CounterSlotsVisible(frame)) return false;
                    Point[] sold = vision.FindSoldSlots(frame, slots, stop);
                    if (sold.Length == 0) freeSlot = slots.Where(slot => SlotMatches(frame, "free", slot))
                        .Select(slot => (Point?)slot).FirstOrDefault();
                    else soldSlot = sold[0];
                    return true;
                }, "Жду, пока ячейки киоска станут видны").ConfigureAwait(false);
                if (!soldSlot.HasValue) return freeSlot;

                Point point = soldSlot.Value;
                Stage("Забираю монеты за проданную партию");
                await Tap(point).ConfigureAwait(false);
                await WaitForRecognition(marked => Matches(marked, "shop") && SlotMatches(marked, "free", point),
                    "Жду свободную ячейку после сбора монет").ConfigureAwait(false);
                result.CollectedSales++;
            }
        }

        private bool CounterSlotsVisible(Bitmap frame)
        {
            if (!Matches(frame, "shop")) return false;
            VisualMarker close = Marker("shopClose");
            return close == null || ScreenVision.Locate(frame, close, ScreenVision.Base(frame, close), 2, 17).HasValue;
        }

        private async Task SetNumber(string counter, string minus, string plus, int goal)
        {
            for (int step = 0; step < 40; step++)
            {
                int current;
                using (Bitmap bitmap = Capture())
                {
                    RequireListing(bitmap);
                    current = ReadNumber(bitmap, counter);
                }
                if (current == goal) return;
                bool increase = current < goal;
                await TapMark(increase ? plus : minus).ConfigureAwait(false);
                bool changed = false;
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    await Task.Delay(120, stop).ConfigureAwait(false);
                    using (Bitmap bitmap = Capture())
                    {
                        RequireListing(bitmap);
                        int next = ReadNumber(bitmap, counter);
                        if (next == current) continue;
                        if (increase ? next < current || next > goal : next > current || next < goal)
                            throw new CycleStop("Счётчик перескочил заданное значение.");
                        changed = true;
                        break;
                    }
                }
                if (!changed) throw new CycleStop("Счётчик остановился.");
            }
            throw new CycleStop("Слишком много изменений счётчика. Проверь размер партии и цену.");
        }

        private async Task SetPrice(int goal)
        {
            bool useMinimum;
            using (Bitmap bitmap = Capture())
            {
                RequireListing(bitmap);
                useMinimum = goal <= 2 && Matches(bitmap, "priceMin") && ReadNumber(bitmap, "price") > goal;
            }
            if (useMinimum)
            {
                await TapMark("priceMin").ConfigureAwait(false);
                await WaitFor(marked =>
                {
                    RequireListing(marked);
                    return ReadNumber(marked, "price") == 1;
                }, "Минимальная цена в одну монету не подтвердилась.").ConfigureAwait(false);
            }
            await SetNumber("price", "priceDown", "priceUp", goal).ConfigureAwait(false);
        }

        private async Task<bool> ChooseAdvertisement()
        {
            using (Bitmap bitmap = Capture())
            {
                RequireListing(bitmap);
                bool free = AdvertisementIsFree(bitmap);
                bool enabled = AdvertisementIsEnabled(bitmap);
                bool wantAd = options.FreeAdvertisement && DateTime.UtcNow >= nextAdvertisementUtc;
                if (wantAd && free && enabled) return true;
                if (wantAd && free && AdvertisementIsOff(bitmap) && Marker("adOn") != null)
                {
                    Stage("Включаю бесплатное объявление");
                    Rectangle expected = ScreenVision.Base(bitmap, Marker("adIcon") ?? Marker("adOff"));
                    Rectangle? button = vision.FindSprite(bitmap, "adIcon", Rectangle.Inflate(expected, 14, 14), stop);
                    await Tap(ScreenVision.Center(button ?? expected)).ConfigureAwait(false);
                    await WaitFor(marked => Matches(marked, "listing") && AdvertisementIsEnabled(marked) && AdvertisementIsFree(marked),
                        "Бесплатное объявление не подтверждено.").ConfigureAwait(false);
                    return true;
                }
                if (AdvertisementIsOff(bitmap)) return false;
                if (!free || !enabled) throw new CycleStop("Неясно, выключена ли реклама и бесплатна ли она.");
            }
            await TapMark("adOn").ConfigureAwait(false);
            await WaitFor(marked => Matches(marked, "listing") && AdvertisementIsOff(marked),
                "Отключение объявления не подтвердилось.").ConfigureAwait(false);
            return false;
        }

        private bool AdvertisementHasPrice(Bitmap bitmap)
        {
            VisualMarker price = Marker("adPaidBadge");
            return price != null && (ScreenVision.Matches(bitmap, price, 14) ||
                ScreenVision.Locate(bitmap, price, ScreenVision.Base(bitmap, price), 6, 14).HasValue);
        }

        private bool AdvertisementIsFree(Bitmap bitmap)
        {
            if (Matches(bitmap, "adUnavailable") || AdvertisementHasPrice(bitmap)) return false;
            return (ScreenVision.Matches(bitmap, Marker("adFree"), 10) &&
                    ScreenVision.Matches(bitmap, Marker("adFreePanel"), 8)) ||
                (ScreenVision.Matches(bitmap, Marker("adFreeAlt"), 10) &&
                    ScreenVision.Matches(bitmap, Marker("adFreePanelAlt"), 8));
        }

        private bool AdvertisementIsOff(Bitmap bitmap)
        {
            if (AdvertisementIsEnabled(bitmap)) return false;
            return Matches(bitmap, "adOff") || Matches(bitmap, "adUnavailable") || Matches(bitmap, "adFreeOff") ||
                (Matches(bitmap, "adPaidOff") && AdvertisementHasPrice(bitmap)) ||
                (AdvertisementIsFree(bitmap) && CountAdvertisementPixels(bitmap, false) >= 35);
        }

        private bool AdvertisementIsEnabled(Bitmap bitmap)
        {
            return Matches(bitmap, "adOn") || CountAdvertisementPixels(bitmap, true) >= 35;
        }

        private int CountAdvertisementPixels(Bitmap image, bool green)
        {
            VisualMarker icon = Marker("adIcon");
            if (icon == null) return 0;
            Rectangle area = ScreenVision.Base(image, icon);
            VisualMarker paidOff = Marker("adPaidOff");
            if (green && paidOff != null)
                area = Rectangle.Union(area, ScreenVision.Base(image, paidOff));
            int count = 0;
            for (int y = area.Top + 7; y < area.Bottom - 11; y += 2)
                for (int x = area.Left + 8; x < area.Right - 6; x += 2)
                {
                    Color pixel = image.GetPixel(x, y);
                    if (green ? pixel.G > 95 && pixel.G - pixel.R > 19 && pixel.G - pixel.B > 35
                        : pixel.R > 185 && pixel.G > 180 && pixel.B > 155 && pixel.R - pixel.B < 60) count++;
                }
            return count;
        }

        private async Task Reconnect(Bitmap frame)
        {
            if (reconnects >= 2 || !Matches(frame, "reconnect"))
                throw new CycleStop("Потеряно соединение. Дождись восстановления и запусти цикл заново.");
            reconnects++;
            Stage("Переподключаюсь");
            await TapMark("reconnect").ConfigureAwait(false);
            await Task.Delay(1800, stop).ConfigureAwait(false);
        }

        private async Task WaitForRecognition(Func<Bitmap, bool> ready, string waiting,
            TimeSpan? timeout = null, string timeoutMessage = null)
        {
            string previous = currentStage;
            bool paused = false;
            var timer = Stopwatch.StartNew();
            while (true)
            {
                using (Bitmap frame = Capture())
                {
                    CheckObstacles(frame);
                    bool recognized = false;
                    try { recognized = ready(frame); }
                    catch (CameraNotFound) { }
                    if (recognized)
                    {
                        if (paused) Stage(previous);
                        return;
                    }
                    if (timeout.HasValue && timer.Elapsed >= timeout.Value) throw new CycleStop(timeoutMessage);
                    if (!paused && timer.Elapsed.TotalSeconds >= 3)
                    {
                        Stage(waiting, frame);
                        paused = true;
                    }
                }
                await Task.Delay(paused ? 900 : 260, stop).ConfigureAwait(false);
            }
        }

        private async Task<bool> WaitFor(Func<Bitmap, bool> predicate, string message, int checks = 12,
            bool handleFull = false, bool allowTimeout = false)
        {
            for (int check = 0; check < checks; check++)
            {
                using (Bitmap bitmap = Capture())
                {
                    if (handleFull && Matches(bitmap, "full"))
                    {
                        capacityExceeded = await CloseFullSilo().ConfigureAwait(false);
                        continue;
                    }
                    CheckObstacles(bitmap);
                    try { if (predicate(bitmap)) return true; }
                    catch (CameraNotFound) { }
                }
                await Task.Delay(260, stop).ConfigureAwait(false);
            }
            if (allowTimeout) return false;
            throw new CycleStop(message);
        }

        private Plot[] ReadPlots(Bitmap bitmap)
        {
            CheckObstacles(bitmap);
            Point offset = FindOffset(bitmap);
            return ReadPlotsAt(bitmap, offset);
        }

        private Plot[] ReadPlotsAt(Bitmap bitmap, Point offset, bool useColorFallback = true)
        {
            var bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            return Enumerable.Range(0, points.Length).Select(index =>
            {
                Point point = Transform(points[index], offset);
                if (!bounds.Contains(point)) return new Plot { Index = index };
                string state = ReadPlot(bitmap, point);
                if (state == "ripe" && ReadCropColor(bitmap, point) == "seeded") state = "seeded";
                bool useFieldColors = useColorFallback && (calibration.Field != null || calibration.FieldTemplateScale > 0);
                if (useFieldColors && (state == null || state == "ripe") &&
                    ReadCropColor(bitmap, new Point(point.X - 8, point.Y + 3)) == "empty" &&
                    ReadCropColor(bitmap, new Point(point.X - 12, point.Y + 1)) == "empty")
                    state = "empty";
                if (useFieldColors && state == null)
                    state = ReadPlot(bitmap, new Point(point.X + 8, point.Y - 4)) ??
                        ReadPlot(bitmap, new Point(point.X - 7, point.Y - 1)) ?? ReadCropColor(bitmap, point);
                return new Plot { Index = index, State = state };
            }).ToArray();
        }

        private string ReadCropColor(Bitmap image, Point point)
        {
            int ripe = 0, green = 0, brown = 0, count = 0;
            for (int y = point.Y - 4; y <= point.Y + 3; y++)
                for (int x = point.X - 6; x <= point.X + 5; x++)
                {
                    if (x < 0 || y < 0 || x >= image.Width || y >= image.Height) continue;
                    Color pixel = image.GetPixel(x, y);
                    count++;
                    if (pixel.R >= 155 && pixel.G >= 120 && pixel.R - pixel.G >= 8 && pixel.R - pixel.G <= 65 &&
                        pixel.G - pixel.B >= 55) ripe++;
                    else if (pixel.G >= 80 && pixel.G - pixel.R >= 12 && pixel.G - pixel.B >= 30) green++;
                    else if (pixel.R - pixel.G >= 24 && pixel.G - pixel.B >= 12) brown++;
                }
            if (count == 0) return null;
            if (ripe * 100 >= count * 53) return "ripe";
            if (green * 100 >= count * 65 || (green * 100 >= count * 19 && brown * 100 >= count * 12)) return "seeded";
            if (brown * 100 >= count * 80) return "empty";
            return null;
        }

        private string ReadPlot(Bitmap image, Point point)
        {
            var grades = new[] { "empty", "seeded", "ripe" }.Select(state => new
            {
                State = state,
                Score = state == "seeded"
                    ? Math.Min(PlotTemplateDistance(image, point, "seeded"), PlotTemplateDistance(image, point, "growing"))
                    : PlotTemplateDistance(image, point, state)
            }).OrderBy(value => value.Score).ToArray();
            return grades[0].Score <= 25 && grades[1].Score - grades[0].Score >= 3 ? grades[0].State : null;
        }

        private double PlotTemplateDistance(Bitmap image, Point point, string key)
        {
            VisualMarker marker = Marker(key);
            return marker == null ? Double.PositiveInfinity :
                ScreenVision.Distance(image, marker, ScaleAroundCenter(ScreenVision.At(image, marker, point), FieldTemplateScale()));
        }

        private Point PlotPoint(Bitmap bitmap, int index, Point offset)
        {
            Point point = Transform(points[index], offset);
            if (!new Rectangle(0, 0, bitmap.Width, bitmap.Height).Contains(point))
                throw new CameraNotFound("Грядка №" + (index + 1) + " вышла из кадра.");
            return point;
        }

        private Point FindOffset(Bitmap bitmap)
        {
            if (!IsFarmScreen(bitmap)) throw new CameraNotFound();
            VisualMarker anchor = Marker("anchor");
            var anchors = new[] { anchor, Marker("anchorRoof"), Marker("anchorSilo") }.Where(marker => marker != null).ToArray();
            cameraOrigin = ScreenVision.Center(ScreenVision.Base(bitmap, anchor));
            VisualMarker stall = Marker("stall");
            Point? current = null;
            double best = 24;
            foreach (VisualMarker referenceMarker in anchors)
                ScoreAnchor(bitmap, referenceMarker, stall, cameraOffset, 18, ref best, ref current);

            if (!current.HasValue)
            {
                double previousScale = cameraScale;
                double bestScale = previousScale;
                foreach (double scale in new[] { previousScale, 1.0, 0.95, 1.05, 0.90, 1.10, 0.85, 1.15, 0.80, 1.20, 0.75, 1.25, 1.30 }.Distinct())
                {
                    cameraScale = scale;
                    double oldBest = best;
                    foreach (VisualMarker referenceMarker in anchors)
                        ScoreAnchor(bitmap, referenceMarker, stall, Point.Empty, Math.Max(bitmap.Width, bitmap.Height),
                            ref best, ref current, Math.Abs(scale - previousScale) * 80);
                    if (stall != null)
                        ScoreAnchor(bitmap, stall, anchor, Point.Empty, Math.Max(bitmap.Width, bitmap.Height),
                            ref best, ref current, Math.Abs(scale - previousScale) * 80);
                    if (best < oldBest) bestScale = scale;
                    if (best < 7) break;
                }
                cameraScale = bestScale;
            }
            if (!current.HasValue) throw new CameraNotFound();
            cameraOffset = current.Value;
            return cameraOffset;
        }

        private void ScoreAnchor(Bitmap image, VisualMarker marker, VisualMarker stall, Point around,
            int radius, ref double best, ref Point? foundOffset, double scalePenalty = 0)
        {
            Rectangle reference = Transform(ScreenVision.Base(image, marker), Point.Empty);
            Rectangle expected = reference;
            expected.Offset(around);
            Rectangle? found = ScreenVision.Locate(image, marker, expected, radius, 36);
            if (!found.HasValue) return;
            Point origin = ScreenVision.Center(reference);
            Point center = ScreenVision.Center(found.Value);
            var delta = new Point(center.X - origin.X, center.Y - origin.Y);
            double score = ScreenVision.Distance(image, marker, found.Value);
            int visiblePlots = 0;
            for (int index = 0; index < points.Length; index++)
                if (ReadPlot(image, Transform(points[index], delta)) != null) visiblePlots++;
            score += (1.0 - (double)visiblePlots / points.Length) * 20 - 7;
            if (stall != null)
            {
                Rectangle shop = Transform(ScreenVision.Base(image, stall), delta);
                double shopScore = ScreenVision.Distance(image, stall, shop);
                if (shopScore <= 26) score = (score * 2 + shopScore) / 3;
                else if (radius > 80) score += 8;
            }
            score += scalePenalty;
            if (score >= best) return;
            best = score;
            foundOffset = delta;
        }

        private sealed class CameraNotFound : Exception
        {
            public CameraNotFound(string message = "Камера сместилась или изменился масштаб. Верни ориентир в кадр.") : base(message) { }
        }

        private Point Transform(Point point, Point offset)
        {
            return new Point(cameraOrigin.X + offset.X + (int)Math.Round((point.X - cameraOrigin.X) * cameraScale),
                cameraOrigin.Y + offset.Y + (int)Math.Round((point.Y - cameraOrigin.Y) * cameraScale));
        }

        private Rectangle Transform(Rectangle area, Point offset)
        {
            Point center = Transform(ScreenVision.Center(area), offset);
            Rectangle scaled = ScaleAroundCenter(area);
            scaled.Location = new Point(center.X - scaled.Width / 2, center.Y - scaled.Height / 2);
            return scaled;
        }

        private Rectangle ScaleAroundCenter(Rectangle area, double referenceScale = 1)
        {
            Point center = ScreenVision.Center(area);
            int width = Math.Max(3, (int)Math.Round(area.Width * cameraScale * referenceScale));
            int height = Math.Max(3, (int)Math.Round(area.Height * cameraScale * referenceScale));
            return new Rectangle(center.X - width / 2, center.Y - height / 2, width, height);
        }

        private double FieldTemplateScale()
        {
            return calibration.FieldTemplateScale > 0 ? calibration.FieldTemplateScale : 1;
        }

        private void CheckObstacles(Bitmap bitmap)
        {
            if (Matches(bitmap, "full")) throw new SiloFull();
            if (Matches(bitmap, "noSeeds")) throw new CycleStop("Недостаточно семян.");
            if (Matches(bitmap, "offline")) throw new CycleStop("Потеряно соединение. Состояние будет считано при новом старте.");
        }

        private sealed class SiloFull : Exception
        {
            public SiloFull() : base("Силос заполнен.") { }
        }

        private Rectangle? LocateTool(Bitmap bitmap, string tool, Point plot)
        {
            var marker = Marker(tool);
            Rectangle expected = ScreenVision.Base(bitmap, marker);
            double templateScale = FieldTemplateScale();
            if (calibration.FieldTemplateScale > 0) expected = ScaleAroundCenter(expected, templateScale);
            VisualMarker target = Marker(tool + "Target");
            if (target != null)
            {
                Point previous = ScreenVision.Center(ScreenVision.Base(bitmap, target));
                Point center = ScreenVision.Center(expected);
                expected.Location = new Point(
                    plot.X + (int)Math.Round((center.X - previous.X) * cameraScale * templateScale) - expected.Width / 2,
                    plot.Y + (int)Math.Round((center.Y - previous.Y) * cameraScale * templateScale) - expected.Height / 2);
            }
            return vision.FindSprite(bitmap, tool, Rectangle.Inflate(expected, 78, 78), stop);
        }

        private bool SlotMatches(Bitmap bitmap, string key, Point point)
        {
            VisualMarker marker = Marker(key);
            return marker != null && ScreenVision.Locate(bitmap, marker, ScreenVision.At(bitmap, marker, point), 3, 18).HasValue;
        }

        private bool WheatSelected(Bitmap bitmap)
        {
            return Matches(bitmap, "selected")
                || (Matches(bitmap, "selectedWheatIcon") && ScreenVision.Matches(bitmap, Marker("selected"), 28));
        }

        private void RequireListing(Bitmap bitmap)
        {
            CheckObstacles(bitmap);
            if (!Matches(bitmap, "listing") || !WheatSelected(bitmap) || !Matches(bitmap, "coins"))
                throw new CycleStop("Форма продажи за монеты изменилась.");
        }

        private VisualMarker Marker(string key)
        {
            VisualMarker found;
            return calibration.Markers.TryGetValue(key, out found) ? found : null;
        }

        private bool Matches(Bitmap bitmap, string key)
        {
            return key == "shop" ? ScreenVision.MatchesShop(bitmap, calibration)
                : ScreenVision.Matches(bitmap, Marker(key), 17);
        }

        private bool IsFarmScreen(Bitmap bitmap)
        {
            return Matches(bitmap, "farm") || ScreenVision.Matches(bitmap, Marker("farmEnvelope"), 13);
        }

        private int ReadNumber(Bitmap bitmap, string key, Point offset = default(Point))
        {
            VisualRegion region;
            if (!calibration.Counters.TryGetValue(key, out region)) throw new CycleStop("Область счётчика не настроена.");
            if (offset != Point.Empty)
            {
                Rectangle area = region.ToRectangle(bitmap.Width, bitmap.Height);
                area.Offset(offset);
                region = VisualRegion.FromRectangle(area, bitmap.Width, bitmap.Height);
            }
            return numbers.Read(bitmap, region, stop, key == "amount");
        }

        private async Task TapMark(string key)
        {
            using (Bitmap bitmap = Capture())
            {
                VisualMarker marker = Marker(key);
                if (marker == null) throw new CycleStop("Не настроена кнопка. " + key);
                Rectangle expected = ScreenVision.Base(bitmap, marker);
                Rectangle? button = vision.FindSprite(bitmap, key, Rectangle.Inflate(expected, 24, 24), stop)
                    ?? ScreenVision.Locate(bitmap, marker, expected, 6, 17);
                if (!button.HasValue) throw new CycleStop("Кнопка не найдена. " + key);
                await Tap(ScreenVision.Center(button.Value)).ConfigureAwait(false);
            }
        }

        private async Task Tap(Point point)
        {
            await surface.TapAsync(calibration.Viewport, point, stop).ConfigureAwait(false);
            await Task.Delay(290, stop).ConfigureAwait(false);
        }

        private Bitmap Capture()
        {
            stop.ThrowIfCancellationRequested();
            Bitmap bitmap;
            bool paused = false;
            while (true)
            {
                if (surface.IsForeground())
                {
                    try { bitmap = surface.Capture(calibration.Viewport); break; }
                    catch (CycleStop) { if (surface.IsForeground()) throw; }
                }
                surface.ClientBounds();
                if (!paused) report("Жду возврата в BlueStacks", null);
                paused = true;
                if (stop.WaitHandle.WaitOne(250)) stop.ThrowIfCancellationRequested();
            }
            if (paused) report(currentStage, null);
            if (lastScreen != null) lastScreen.Dispose();
            lastScreen = (Bitmap)bitmap.Clone();
            return bitmap;
        }

        private void Stage(string text, Bitmap snapshot = null)
        {
            stop.ThrowIfCancellationRequested();
            currentStage = text;
            report(text, snapshot);
        }

        public void Dispose()
        {
            if (lastScreen != null) lastScreen.Dispose();
        }

        private sealed class Plot
        {
            public int Index;
            public string State;
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Views;

/// <summary>グループ別の自動実行サイクルを円形で表示し、HITLの承認や一括ON/OFFを行う画面。</summary>
public partial class ScheduleCycleWindow : Window
{
    private readonly ScheduleCycleViewModel _viewModel;
    private readonly Action _openScheduleList;
    private readonly DispatcherTimer _timer;
    private readonly RotateTransform _flowRotate = new(0, ScheduleCycleViewModel.Center, ScheduleCycleViewModel.Center);
    private Canvas? _flowMotionCanvas;
    private bool _isFlowAnimating;
    private Point _stepDragStart;
    private GroupFlowStepViewModel? _draggedStep;

    /// <summary>画面を作る。</summary>
    /// <param name="schedule">自動実行の状態</param>
    /// <param name="openScheduleList">予約一覧・編集窓を開く処理</param>
    /// <param name="activateMainWindow">メイン画面(会議室)を前面に出す処理</param>
    /// <param name="openApprovalDetail">承認待ちの詳細ウィンドウを開く処理(JobId)</param>
    public ScheduleCycleWindow(ScheduleViewModel schedule, Action openScheduleList, Action? activateMainWindow = null, Action<string>? openApprovalDetail = null)
    {
        InitializeComponent();
        _openScheduleList = openScheduleList;
        _viewModel = new ScheduleCycleViewModel(schedule, () => DateTime.Now, activateMainWindow, ConfirmDeleteGroup, openApprovalDetail);
        DataContext = _viewModel;
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ScheduleCycleViewModel.SelectedGroup) or nameof(ScheduleCycleViewModel.SelectedNode))
                Dispatcher.InvokeAsync(RenderCycle);
            else if (e.PropertyName is nameof(ScheduleCycleViewModel.IsGroupRunningOrWaiting) or nameof(ScheduleCycleViewModel.HasPendingApproval))
                Dispatcher.InvokeAsync(UpdateFlowAnimation);
        };
        _viewModel.Nodes.CollectionChanged += (_, _) => Dispatcher.InvokeAsync(RenderCycle);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _timer.Tick += (_, _) => _viewModel.RefreshIfRunning();
        _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            _isFlowAnimating = false;
            _flowRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        };

        RenderCycle();
    }

    private void OnSelectGroup(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name }) _viewModel.SelectedGroup = name;
    }

    private void OnDeleteGroup(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ScheduleGroupTab tab }) _viewModel.DeleteGroup(tab);
    }

    private bool ConfirmDeleteGroup(string name, int count)
    {
        var detail = count > 0
            ? $"グループ「{name}」を削除しますか？\n（所属している {count} 件の工程は「未分類」に戻り、予約自体は消えません）"
            : $"グループ「{name}」を削除しますか？";
        return MessageBox.Show(this, detail, "グループの削除", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    private void OnGroupTabDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ScheduleGroupTab tab }) return;
        tab.BeginRename();
        e.Handled = true;
    }

    private void OnGroupTabRenameKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ScheduleGroupTab tab }) return;
        if (e.Key == Key.Enter)
        {
            _viewModel.CommitRenameGroup(tab);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            tab.CancelRename();
            e.Handled = true;
        }
    }

    private void OnGroupTabRenameLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScheduleGroupTab tab } && tab.IsRenaming)
            _viewModel.CommitRenameGroup(tab);
    }

    private void OnGroupTabRenameVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box)
        {
            Dispatcher.InvokeAsync(() =>
            {
                box.Focus();
                box.SelectAll();
            });
        }
    }

    private void OnMoveStepUp(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: GroupFlowStepViewModel step }) _viewModel.MoveStep(step, -1);
    }

    private void OnMoveStepDown(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: GroupFlowStepViewModel step }) _viewModel.MoveStep(step, 1);
    }

    private void OnRemoveStep(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: GroupFlowStepViewModel step }) _viewModel.RemoveStep(step);
    }

    private void OnAddNewStep(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanEditFlow) return;
        var dialog = new StepEditWindow(_viewModel.CreateStepEditor(null)) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is { } created)
            _viewModel.AddNewStep(created);
    }

    private void OnEditStep(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanEditFlow || sender is not Button { Tag: GroupFlowStepViewModel step }) return;
        var dialog = new StepEditWindow(_viewModel.CreateStepEditor(step.Job)) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is { } updated)
            _viewModel.UpdateStep(step, updated);
    }

    private void OnOpenScheduleList(object sender, RoutedEventArgs e) => _openScheduleList();

    /// <summary>文字装飾(Run等)を含むクリック元から親を辿り、入力欄やボタン上の操作かを判定する。</summary>
    public static bool IsInteractiveControl(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is ButtonBase or TextBoxBase) return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    private void OnFlowStepPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _draggedStep = null;
        if (!_viewModel.CanEditFlow || sender is not FrameworkElement { DataContext: GroupFlowStepViewModel step }) return;
        if (IsInteractiveControl(e.OriginalSource as DependencyObject)) return;
        _stepDragStart = e.GetPosition(this);
        _draggedStep = step;
    }

    private void OnFlowStepPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedStep is null) return;
        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _stepDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _stepDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }
        var step = _draggedStep;
        _draggedStep = null;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(typeof(GroupFlowStepViewModel), step), DragDropEffects.Move);
    }

    private void OnFlowStepDragOver(object sender, DragEventArgs e)
    {
        if (!_viewModel.CanEditFlow
            || !e.Data.GetDataPresent(typeof(GroupFlowStepViewModel))
            || sender is not FrameworkElement { DataContext: GroupFlowStepViewModel })
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void OnFlowStepDrop(object sender, DragEventArgs e)
    {
        if (!_viewModel.CanEditFlow
            || e.Data.GetData(typeof(GroupFlowStepViewModel)) is not GroupFlowStepViewModel sourceStep
            || sender is not FrameworkElement { DataContext: GroupFlowStepViewModel targetStep })
        {
            return;
        }
        var targetIndex = _viewModel.FlowSteps.IndexOf(targetStep);
        if (targetIndex >= 0) _viewModel.MoveStepTo(sourceStep, targetIndex);
        e.Handled = true;
    }

    /// <summary>円形軌道・円弧つながり線・各工程ノードを Canvas に描き直す。</summary>
    private void RenderCycle()
    {
        var canvas = CycleCanvas;
        canvas.Children.Clear();
        _flowMotionCanvas = null;
        var nodes = _viewModel.Nodes;
        if (nodes.Count == 0)
        {
            UpdateFlowAnimation();
            return;
        }

        // ベースの円軌道
        var ring = new Ellipse
        {
            Width = ScheduleCycleViewModel.Radius * 2,
            Height = ScheduleCycleViewModel.Radius * 2,
            Stroke = new SolidColorBrush(Color.FromArgb(70, 148, 163, 184)),
            StrokeThickness = 2,
            StrokeDashArray = new DoubleCollection { 4, 3 },
        };
        Canvas.SetLeft(ring, ScheduleCycleViewModel.Center - ScheduleCycleViewModel.Radius);
        Canvas.SetTop(ring, ScheduleCycleViewModel.Center - ScheduleCycleViewModel.Radius);
        canvas.Children.Add(ring);

        // 工程間の円弧つながり線(状態に応じて進捗色分け: 完了=緑 / 進行中=水色 / 未到達=グレー破線)
        for (var i = 0; i < nodes.Count; i++)
        {
            var cur = nodes[i];
            var next = nodes[(i + 1) % nodes.Count];
            AddArcConnector(canvas, cur, next);
        }

        // 差し戻し・やり直し直後の逆走アーク / リトライリング
        AddRewindOverlay(canvas, nodes, _viewModel.LastRewind);

        // 実行中に時計回りへ回転する矢印レイヤー(ノードカードの下をくぐる)
        _flowMotionCanvas = CreateFlowMotionCanvas();
        canvas.Children.Add(_flowMotionCanvas);

        // 各工程ノード(通常タスク＋ユーザータスク)
        foreach (var node in nodes)
        {
            var card = CreateNodeCard(node);
            AddNodePulseRing(canvas, node, card);
            canvas.Children.Add(card);
        }

        UpdateFlowAnimation();
    }

    /// <summary>実行中に時計回りへ回転させる矢印リングを作成する。</summary>
    private Canvas CreateFlowMotionCanvas()
    {
        var layer = new Canvas
        {
            Width = ScheduleCycleViewModel.Center * 2,
            Height = ScheduleCycleViewModel.Center * 2,
            IsHitTestVisible = false,
            RenderTransform = _flowRotate,
        };
        var accent = new SolidColorBrush(Color.FromRgb(56, 189, 248));
        for (var deg = 0.0; deg < 360.0; deg += 90.0)
            AddArcArrow(layer, deg, accent, len: 7.5, halfW: 5.0);
        return layer;
    }

    /// <summary>輪が実行中(HITL一時停止中を除く)のときだけ、矢印を時計回りに回し続ける。</summary>
    private void UpdateFlowAnimation()
    {
        var shouldAnimate = _flowMotionCanvas is not null
            && _viewModel.IsGroupRunningOrWaiting
            && !_viewModel.HasPendingApproval;
        if (_flowMotionCanvas is not null)
            _flowMotionCanvas.Visibility = shouldAnimate ? Visibility.Visible : Visibility.Collapsed;

        if (shouldAnimate == _isFlowAnimating) return;
        _isFlowAnimating = shouldAnimate;
        if (shouldAnimate)
        {
            var anim = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(5))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            _flowRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
        }
        else
        {
            _flowRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        }
    }

    /// <summary>2つのノード間を円周に沿った円弧と進行方向矢じりで結ぶ(進捗に応じて色分け)。</summary>
    private static void AddArcConnector(Canvas canvas, CycleNodeViewModel from, CycleNodeViewModel to)
    {
        var (strokeColor, thickness, isDashed) = ResolveArcStyle(from, to);
        var stroke = new SolidColorBrush(strokeColor);
        var delta = (to.AngleDeg - from.AngleDeg + 360.0) % 360.0;

        if (delta <= 0.01)
        {
            // 1工程のみでの自己ループは円周全体を描画する
            var fullLoop = new Ellipse
            {
                Width = ScheduleCycleViewModel.Radius * 2,
                Height = ScheduleCycleViewModel.Radius * 2,
                Stroke = stroke,
                StrokeThickness = thickness,
            };
            if (isDashed) fullLoop.StrokeDashArray = new DoubleCollection { 4, 3 };
            Canvas.SetLeft(fullLoop, ScheduleCycleViewModel.Center - ScheduleCycleViewModel.Radius);
            Canvas.SetTop(fullLoop, ScheduleCycleViewModel.Center - ScheduleCycleViewModel.Radius);
            canvas.Children.Add(fullLoop);
            AddArcArrow(canvas, from.AngleDeg + 180.0, stroke);
            return;
        }

        var figure = new PathFigure { StartPoint = new Point(from.X, from.Y), IsClosed = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = new Point(to.X, to.Y),
            Size = new Size(ScheduleCycleViewModel.Radius, ScheduleCycleViewModel.Radius),
            IsLargeArc = delta > 180.0,
            SweepDirection = SweepDirection.Clockwise,
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        var path = new Path
        {
            Data = geometry,
            Stroke = stroke,
            StrokeThickness = thickness,
        };
        if (isDashed) path.StrokeDashArray = new DoubleCollection { 4, 3 };
        canvas.Children.Add(path);
        AddArcArrow(canvas, from.AngleDeg + delta * 0.5, stroke);
    }

    private static (Color Color, double Thickness, bool IsDashed) ResolveArcStyle(CycleNodeViewModel from, CycleNodeViewModel to)
    {
        if (from.Status == CycleNodeStatus.Completed)
            return (Color.FromArgb(215, 34, 197, 94), 3.0, false);
        if (from.Status == CycleNodeStatus.Running
            || from.Status == CycleNodeStatus.WaitingApproval
            || to.Status == CycleNodeStatus.Running
            || to.Status == CycleNodeStatus.PendingNext)
            return (Color.FromArgb(235, 56, 189, 248), 3.2, false);
        return (Color.FromArgb(115, 148, 163, 184), 2.0, true);
    }

    /// <summary>差し戻し(逆走アーク)またはやり直し(回転リトライリング)を輪の上に重ねて描く。</summary>
    private static void AddRewindOverlay(Canvas canvas, IReadOnlyList<CycleNodeViewModel> nodes, ScheduleViewModel.GroupRewindInfo? rewind)
    {
        if (rewind is null) return;
        var fromNode = nodes.FirstOrDefault(n => !n.IsUserTask && n.JobId == rewind.FromJobId);
        var toNode = nodes.FirstOrDefault(n => !n.IsUserTask && n.JobId == rewind.ToJobId);
        if (fromNode is null || toNode is null) return;

        var orange = Color.FromRgb(249, 115, 22);
        var stroke = new SolidColorBrush(orange);

        if (rewind.StepOffset == 0 || fromNode == toNode)
        {
            // 同じ工程をやり直し: ノード周囲に回転するリトライ光輪
            const double ringRadius = 26;
            var rotate = new RotateTransform(0, ringRadius, ringRadius);
            var ring = new Ellipse
            {
                Width = ringRadius * 2,
                Height = ringRadius * 2,
                Stroke = stroke,
                StrokeThickness = 2.4,
                StrokeDashArray = new DoubleCollection { 5, 3 },
                IsHitTestVisible = false,
                RenderTransform = rotate,
            };
            Canvas.SetLeft(ring, toNode.X - ringRadius);
            Canvas.SetTop(ring, toNode.Y - ringRadius);
            canvas.Children.Add(ring);
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(2.4))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            rotate.BeginAnimation(RotateTransform.AngleProperty, spin);
            return;
        }

        // 1つ前の工程へ差し戻し: 内側円周に反時計回りの逆走アーク＋流れる破線アニメーション
        const double innerRadius = ScheduleCycleViewModel.Radius - 22;
        var fromRad = fromNode.AngleDeg * Math.PI / 180.0;
        var toRad = toNode.AngleDeg * Math.PI / 180.0;
        var startPt = new Point(
            ScheduleCycleViewModel.Center + innerRadius * Math.Cos(fromRad),
            ScheduleCycleViewModel.Center + innerRadius * Math.Sin(fromRad));
        var endPt = new Point(
            ScheduleCycleViewModel.Center + innerRadius * Math.Cos(toRad),
            ScheduleCycleViewModel.Center + innerRadius * Math.Sin(toRad));
        var ccwDelta = (fromNode.AngleDeg - toNode.AngleDeg + 360.0) % 360.0;

        var figure = new PathFigure { StartPoint = startPt, IsClosed = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = endPt,
            Size = new Size(innerRadius, innerRadius),
            IsLargeArc = ccwDelta > 180.0,
            SweepDirection = SweepDirection.Counterclockwise,
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        var path = new Path
        {
            Data = geometry,
            Stroke = stroke,
            StrokeThickness = 3.0,
            StrokeDashArray = new DoubleCollection { 5, 3 },
            IsHitTestVisible = false,
        };
        canvas.Children.Add(path);

        var dashAnim = new DoubleAnimation(16, 0, TimeSpan.FromSeconds(0.9))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        path.BeginAnimation(Shape.StrokeDashOffsetProperty, dashAnim);

        var midAngle = fromNode.AngleDeg - ccwDelta * 0.5;
        AddArcArrow(canvas, midAngle, stroke, len: 6.5, halfW: 4.5, radius: innerRadius, counterclockwise: true);
    }

    /// <summary>実行中・確認待ちノードの背後に呼吸するパルス光輪を配置する。</summary>
    private static void AddNodePulseRing(Canvas canvas, CycleNodeViewModel node, Border card)
    {
        if (node.Status != CycleNodeStatus.Running && node.Status != CycleNodeStatus.WaitingApproval) return;

        var pulseColor = node.Status == CycleNodeStatus.Running
            ? Color.FromRgb(56, 189, 248)
            : Color.FromRgb(245, 158, 11);
        var w = card.DesiredSize.Width + 10;
        var h = card.DesiredSize.Height + 10;
        var scale = new ScaleTransform(1.0, 1.0, w / 2.0, h / 2.0);
        var ring = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(node.IsUserTask ? 14 : 18),
            BorderBrush = new SolidColorBrush(pulseColor),
            BorderThickness = new Thickness(2.2),
            Background = new SolidColorBrush(Color.FromArgb(40, pulseColor.R, pulseColor.G, pulseColor.B)),
            IsHitTestVisible = false,
            RenderTransform = scale,
        };
        Canvas.SetLeft(ring, Canvas.GetLeft(card) - 5);
        Canvas.SetTop(ring, Canvas.GetTop(card) - 5);
        canvas.Children.Add(ring);

        var duration = TimeSpan.FromSeconds(1.1);
        var opacityAnim = new DoubleAnimation(0.9, 0.25, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        var scaleAnim = new DoubleAnimation(1.0, 1.12, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        ring.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    /// <summary>円弧の中間点に進行方向を示す矢じりを置く。</summary>
    private static void AddArcArrow(Canvas canvas, double angleDeg, Brush fill, double len = 5.5, double halfW = 4.0,
        double radius = ScheduleCycleViewModel.Radius, bool counterclockwise = false)
    {
        var rad = angleDeg * Math.PI / 180.0;
        var cx = ScheduleCycleViewModel.Center + radius * Math.Cos(rad);
        var cy = ScheduleCycleViewModel.Center + radius * Math.Sin(rad);
        // 時計回り接線方向: (-sin, cos)、反時計回りは符号反転
        var dir = counterclockwise ? -1.0 : 1.0;
        var tx = -Math.Sin(rad) * dir;
        var ty = Math.Cos(rad) * dir;
        // 動径方向(外側): (cos, sin)
        var rx = Math.Cos(rad);
        var ry = Math.Sin(rad);

        var tip = new Point(cx + tx * len, cy + ty * len);
        var left = new Point(cx - tx * len * 0.6 + rx * halfW, cy - ty * len * 0.6 + ry * halfW);
        var right = new Point(cx - tx * len * 0.6 - rx * halfW, cy - ty * len * 0.6 - ry * halfW);
        canvas.Children.Add(new Polygon
        {
            Points = new PointCollection { tip, left, right },
            Fill = fill,
        });
    }

    /// <summary>工程またはユーザータスクのノードカードを作り、クリック選択を紐付ける。</summary>
    private Border CreateNodeCard(CycleNodeViewModel node)
    {
        var isSelected = _viewModel.SelectedNode?.StepIndex == node.StepIndex
            && _viewModel.SelectedNode?.JobId == node.JobId
            && _viewModel.SelectedNode?.IsUserTask == node.IsUserTask;
        var fill = node.Status switch
        {
            CycleNodeStatus.Running => Color.FromRgb(56, 189, 248),
            CycleNodeStatus.WaitingApproval => Color.FromRgb(245, 158, 11),
            CycleNodeStatus.PendingNext => Color.FromRgb(168, 85, 247),
            CycleNodeStatus.Completed => Color.FromRgb(34, 197, 94),
            CycleNodeStatus.Error => Color.FromRgb(239, 68, 68),
            CycleNodeStatus.Disabled => Color.FromRgb(100, 116, 139),
            _ => Color.FromRgb(148, 163, 184),
        };

        var bg = node.IsUserTask
            ? Color.FromArgb(240, 48, 36, 18)
            : Color.FromArgb(235, 30, 41, 59);
        var borderColor = isSelected ? Colors.White : (node.IsUserTask && node.Status != CycleNodeStatus.WaitingApproval ? Color.FromRgb(251, 191, 36) : fill);

        var card = new Border
        {
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = new Thickness(isSelected ? 2.5 : 1.5),
            CornerRadius = new CornerRadius(node.IsUserTask ? 10 : 14),
            Padding = new Thickness(9, 5, 9, 5),
            Cursor = Cursors.Hand,
            ToolTip = node.IsUserTask
                ? $"⏸ {node.Name} (工程{node.Order}のあと)\n{node.StatusText}"
                : $"{node.Order}. {node.Name}\n{node.StatusText}",
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        if (node.IsUserTask)
        {
            row.Children.Add(new TextBlock
            {
                Text = "⏸ ",
                Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(new TextBlock
            {
                Text = node.Name,
                Foreground = new SolidColorBrush(Color.FromRgb(254, 243, 199)),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
            });
        }
        else
        {
            row.Children.Add(new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = new SolidColorBrush(fill),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0),
            });
            row.Children.Add(new TextBlock
            {
                Text = $"{node.Order}. {node.Name}",
                Foreground = Brushes.White,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                MaxWidth = 112,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        card.Child = row;

        card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = card.DesiredSize.Width;
        var h = card.DesiredSize.Height;
        Canvas.SetLeft(card, Math.Clamp(node.X - w / 2, 4, ScheduleCycleViewModel.CanvasSize - w - 4));
        Canvas.SetTop(card, Math.Clamp(node.Y - h / 2, 4, ScheduleCycleViewModel.CanvasSize - h - 4));

        card.MouseLeftButtonUp += (_, _) => _viewModel.SelectedNode = node;
        return card;
    }
}

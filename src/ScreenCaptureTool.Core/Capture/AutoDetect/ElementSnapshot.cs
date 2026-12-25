using System;
using System.Collections.Generic;
using System.Drawing;
using ScreenCaptureTool.Platform;
using ScreenCaptureTool.Platform.Accessibility;

namespace ScreenCaptureTool.Core.Capture.AutoDetect
{
    /// <summary>
    /// 单个顶级窗口的 UIA 元素矩形快照。
    ///
    /// 设计动机（2026-08-25 快照架构重构，2026-12-25 树形层叠修复）：
    /// - UIA <c>ElementFromPoint</c> 依赖提供方/核心的命中下钻，对 Chromium/Electron 等自绘应用
    ///   经常只返回到窗口/渲染层（表现为"探测不进去"）；而这些应用的控件子树本身是完整的。
    /// - 旧拍扁数组丢掉了父子链与兄弟绘制序，导致浮层弹窗/大图详情页（如花瓣/小红书灯箱）
    ///   被底层面积更小的瀑布流卡片反超。现保留 ParentIndex 与逆序 DFS 遍历序（后渲染的兄弟节点
    ///   与 body 末尾浮层先入数组），命中时优先前景最深叶节点并沿真实父链回溯。
    /// - 截图会话期间屏幕内容被冻结，元素几何在一个会话内不会变化——快照天然贴合该语义。
    ///
    /// 线程模型：Build 可在任意线程调用（CUIAutomation 为 free-threaded）；
    /// 构建完成后对象不可变，可安全跨线程读取。
    /// </summary>
    internal readonly struct SnapshotNode
    {
        public readonly Rectangle Rect;
        public readonly int ParentIndex;
        public readonly int SubtreeEnd;
        public readonly bool HasValidRect;

        public SnapshotNode(Rectangle rect, int parentIndex, int subtreeEnd, bool hasValidRect)
        {
            Rect = rect;
            ParentIndex = parentIndex;
            SubtreeEnd = subtreeEnd;
            HasValidRect = hasValidRect;
        }
    }

    internal sealed class ElementSnapshot
    {
        // UIA_BoundingRectanglePropertyId / UIA_IsOffscreenPropertyId
        private static readonly int[] CachedPropertyIds = { 30001, 30022 };

        // 防御性上限：病态巨型树（某些 Chromium 页面可达数万节点）直接截断，避免内存与时间失控
        private const int MaxNodes = 8000;

        /// <summary>快照对应的顶级窗口句柄。</summary>
        public IntPtr Hwnd { get; }

        /// <summary>窗口外框（DWM 延展框，与用户视觉一致），作为命中链的最终兜底层级。</summary>
        public Rectangle WindowRect { get; }

        /// <summary>保留父子关系与前景优先序的节点数组（逆序前序 DFS：索引越小越靠前/后渲染）。</summary>
        public SnapshotNode[] Nodes { get; }

        /// <summary>有效矩形节点总数（用于判断无障碍树是否塌缩/冷树）。</summary>
        public int ValidNodeCount { get; }

        private ElementSnapshot(IntPtr hwnd, Rectangle windowRect, SnapshotNode[] nodes, int validNodeCount)
        {
            Hwnd = hwnd;
            WindowRect = windowRect;
            Nodes = nodes;
            ValidNodeCount = validNodeCount;
        }

        internal static ElementSnapshot CreateForTesting(Rectangle windowRect, SnapshotNode[] nodes)
        {
            int valid = 0;
            for (int i = 0; i < nodes.Length; i++)
                if (nodes[i].HasValidRect) valid++;
            return new ElementSnapshot(IntPtr.Zero, windowRect, nodes, valid);
        }

        /// <summary>
        /// 构建指定顶级窗口的元素快照。窗口无可用 UIA 子树（未激活/不支持）时返回 null。
        /// 耗时随节点数线性增长（一次批量 COM 往返），调用方应放在后台线程。
        /// </summary>
        public static ElementSnapshot? Build(IntPtr hwnd, Rectangle windowRect)
        {
            if (hwnd == IntPtr.Zero) return null;

            IntPtr pReq = IntPtr.Zero;
            IntPtr pRoot = IntPtr.Zero;
            try
            {
                pReq = UIAutomationHelper.CreateCacheRequest(CachedPropertyIds, UIAutomationHelper.TreeScopeSubtree);
                if (pReq == IntPtr.Zero) return null;

                // 一次 COM 往返：整棵子树的 BoundingRectangle/IsOffscreen 随元素一起缓存返回
                pRoot = UIAutomationHelper.ElementFromHandleBuildCache(hwnd, pReq);
                if (pRoot == IntPtr.Zero) return null;

                var nodes = new List<SnapshotNode>(256);
                int validCount = 0;
                var stack = new Stack<(IntPtr Element, int ParentIndex)>();
                stack.Push((pRoot, -1));
                pRoot = IntPtr.Zero; // 所有权移交给栈，循环内统一释放
                bool isRoot = true;

                while (stack.Count > 0)
                {
                    var (pElement, parentIndex) = stack.Pop();
                    try
                    {
                        int myIndex;
                        if (isRoot)
                        {
                            // 根元素自身矩形跳过（由 WindowRect 作为链尾兜底，避免与 DWM 边框矩形重复）
                            myIndex = -1;
                            isRoot = false;
                        }
                        else
                        {
                            bool offscreen = UIAutomationHelper.GetCachedIsOffscreen(pElement);
                            Rectangle? r = offscreen ? null : UIAutomationHelper.GetCachedBoundingRectangle(pElement);
                            bool valid = !offscreen && r.HasValue && r.Value.Width >= 2 && r.Value.Height >= 2;
                            myIndex = nodes.Count;
                            nodes.Add(new SnapshotNode(valid ? r!.Value : Rectangle.Empty, parentIndex, myIndex, valid));
                            if (valid) validCount++;
                        }

                        if (nodes.Count >= MaxNodes) break;

                        IntPtr pArray = UIAutomationHelper.GetCachedChildren(pElement);
                        if (pArray != IntPtr.Zero)
                        {
                            try
                            {
                                // 正序压栈 → LIFO 弹栈时逆序访问：后渲染兄弟节点（浮层/弹窗）优先入数组
                                int count = UIAutomationHelper.GetElementArrayLength(pArray);
                                for (int i = 0; i < count; i++)
                                {
                                    IntPtr pChild = UIAutomationHelper.GetElementArrayItem(pArray, i);
                                    if (pChild != IntPtr.Zero) stack.Push((pChild, myIndex));
                                }
                            }
                            finally
                            {
                                UIAutomationHelper.ReleaseCOM(pArray);
                            }
                        }
                    }
                    finally
                    {
                        UIAutomationHelper.ReleaseCOM(pElement);
                    }
                }

                // 栈中剩余元素（因 MaxNodes 截断）也要释放
                while (stack.Count > 0)
                    UIAutomationHelper.ReleaseCOM(stack.Pop().Element);

                var arr = nodes.ToArray();
                for (int i = arr.Length - 1; i >= 0; i--)
                {
                    int p = arr[i].ParentIndex;
                    if (p >= 0 && arr[i].SubtreeEnd > arr[p].SubtreeEnd)
                        arr[p] = new SnapshotNode(arr[p].Rect, arr[p].ParentIndex, arr[i].SubtreeEnd, arr[p].HasValidRect);
                }

                return new ElementSnapshot(hwnd, windowRect, arr, validCount);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ElementSnapshot.Build threw: " + ex.Message);
                if (pRoot != IntPtr.Zero) UIAutomationHelper.ReleaseCOM(pRoot);
                return null;
            }
            finally
            {
                if (pReq != IntPtr.Zero) UIAutomationHelper.ReleaseCOM(pReq);
            }
        }

        /// <summary>
        /// 内存命中测试：优先选择前景最深层叶子节点（解决浮层大图覆盖底层小卡片时的穿透误选），
        /// 再沿真实父链向上回溯至顶级窗口（链首最小，滚轮可逐级放大）。
        /// </summary>
        public Rectangle[]? HitTestChain(Point screenPoint, int maxDepth = 15)
        {
            SnapshotNode[] nodes = Nodes;
            List<int>? hits = null;
            for (int i = 0; i < nodes.Length; i++)
            {
                if (nodes[i].HasValidRect && nodes[i].Rect.Contains(screenPoint))
                    (hits ??= new List<int>(16)).Add(i);
            }
            if (hits == null || hits.Count == 0) return null;

            // 前序 DFS 序下，节点 i 的后代严格落在连续区间 (i, SubtreeEnd]；
            // 因此 hits[k] 为命中集合中的叶节点，当且仅当紧邻的 hits[k+1] 不在其子树内。
            var leaves = new List<int>(hits.Count);
            for (int k = 0; k < hits.Count; k++)
            {
                int idx = hits[k];
                bool hasHitDescendant = k + 1 < hits.Count && hits[k + 1] <= nodes[idx].SubtreeEnd;
                if (!hasHitDescendant)
                    leaves.Add(idx);
            }
            if (leaves.Count == 0) return null;

            // 防止挂载在 body 末尾的近全屏透明容器/遮罩空壳吞掉真实内容命中
            bool IsNearFullscreen(Rectangle r) =>
                WindowRect.Width > 0 && WindowRect.Height > 0 &&
                r.Width >= WindowRect.Width * 0.88 && r.Height >= WindowRect.Height * 0.88;

            int bestLeaf = leaves[0];
            if (leaves.Count > 1 && IsNearFullscreen(nodes[bestLeaf].Rect))
            {
                for (int k = 1; k < leaves.Count; k++)
                {
                    if (!IsNearFullscreen(nodes[leaves[k]].Rect))
                    {
                        bestLeaf = leaves[k];
                        break;
                    }
                }
            }

            // 沿真实 ParentIndex 回溯祖先链
            var chain = new List<Rectangle>(maxDepth);
            int cur = bestLeaf;
            while (cur >= 0 && chain.Count < maxDepth)
            {
                if (nodes[cur].HasValidRect && !ContainsSimilar(chain, nodes[cur].Rect))
                    chain.Add(nodes[cur].Rect);
                cur = nodes[cur].ParentIndex;
            }

            // 窗口矩形收尾（DWM 视觉边框），保证链尾一定是窗口级
            if (WindowRect.Width > 0 && WindowRect.Height > 0 &&
                WindowRect.Contains(screenPoint) && !ContainsSimilar(chain, WindowRect) &&
                chain.Count < maxDepth)
            {
                chain.Add(WindowRect);
            }

            return chain.Count > 0 ? chain.ToArray() : null;
        }

        /// <summary>近似去重：四边偏差均在小容差内视为同一矩形（±8px 覆盖 DWM 不可见边框差）。</summary>
        private static bool ContainsSimilar(List<Rectangle> chain, Rectangle r)
        {
            const int tol = 8;
            for (int i = 0; i < chain.Count; i++)
            {
                Rectangle c = chain[i];
                if (Math.Abs(c.Left - r.Left) <= tol && Math.Abs(c.Top - r.Top) <= tol &&
                    Math.Abs(c.Width - r.Width) <= tol * 2 && Math.Abs(c.Height - r.Height) <= tol * 2)
                    return true;
            }
            return false;
        }
    }
}

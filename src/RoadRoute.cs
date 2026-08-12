using System;
using System.Collections.Generic;
using UnityEngine;
using Il2CppPathfinding;

namespace Drivers
{
    /// <summary>
    /// The mod's own road routing.
    ///
    /// The game ships the A* Pathfinding Project with point graphs for its road network, but
    /// its path *searches* never complete in this build - every request, the game's own
    /// traffic included, dies with "searched all reachable nodes, could not find target"
    /// (always the same node count, which smells like a start/goal snapped onto the wrong
    /// graph). The graph data itself is fine: nodes, positions and connections all read
    /// cleanly. So this class copies the graphs into managed arrays once per scene and runs
    /// an ordinary Dijkstra over them, which is what lets a driver's van be *driven* across
    /// town instead of hidden for a timer.
    ///
    /// Everything here is defensive: any interop hiccup degrades to "no route", and the
    /// caller falls back to the timed-absence transit that always worked.
    /// </summary>
    internal static class RoadRoute
    {
        private static Vector3[] _pos;
        private static int[][] _next;      // directed adjacency: node ordinal -> neighbours
        private static uint[][] _cost;     // parallel to _next
        private static bool _built;
        private static bool _buildFailed;

        internal static void ResetSceneState()
        {
            _pos = null;
            _next = null;
            _cost = null;
            _built = false;
            _buildFailed = false;
        }

        internal static bool Available => Build();

        internal static int NodeCount => Build() ? _pos.Length : 0;

        /// <summary>
        /// A drivable polyline from near <paramref name="start"/> to near
        /// <paramref name="end"/>, or null when no route exists. The first point is the road
        /// node nearest the start (the van is placed onto it), the last the node nearest the
        /// destination (the park-align covers the remaining metres into the bay).
        /// </summary>
        internal static List<Vector3> FindRoute(Vector3 start, Vector3 end)
        {
            if (!Build()) return null;

            int from = Nearest(start);
            int to = Nearest(end);
            if (from < 0 || to < 0 || from == to) return null;

            int[] cameFrom = Dijkstra(from, to);
            if (cameFrom == null) return null;

            var route = new List<Vector3>();
            for (int at = to; at != -1; at = cameFrom[at]) route.Add(_pos[at]);
            route.Reverse();
            return route.Count >= 2 ? route : null;
        }

        /// <summary>Metres along a polyline.</summary>
        internal static float Length(List<Vector3> route)
        {
            if (route == null || route.Count < 2) return 0f;
            float total = 0f;
            for (int i = 1; i < route.Count; i++) total += Vector3.Distance(route[i - 1], route[i]);
            return total;
        }

        /// <summary>How close the nearest road node is - a sanity check before committing.</summary>
        internal static float DistanceToNetwork(Vector3 point)
        {
            if (!Build()) return float.MaxValue;
            int n = Nearest(point);
            return n < 0 ? float.MaxValue : Vector3.Distance(point, _pos[n]);
        }

        /// <summary>The nearest road node's position, for stashing things somewhere sane.</summary>
        internal static Vector3? NearestNodePosition(Vector3 point)
        {
            if (!Build()) return null;
            int n = Nearest(point);
            return n < 0 ? (Vector3?)null : _pos[n];
        }

        /// <summary>One-line description of what was indexed, for probes and logs.</summary>
        internal static string Describe()
        {
            if (!Build()) return "road graph unavailable";
            int edges = 0;
            for (int i = 0; i < _next.Length; i++) edges += _next[i].Length;
            return _pos.Length + " road node(s), " + edges + " directed edge(s)";
        }

        // ------------------------------------------------------------------ graph copy

        private static bool Build()
        {
            if (_built) return true;
            if (_buildFailed) return false;

            try
            {
                Il2Cpp.AstarPath astar = Il2Cpp.AstarPath.active;
                var graphs = astar != null && astar.data != null ? astar.data.graphs : null;
                if (graphs == null || graphs.Length == 0)
                {
                    DriversMod.Verbose("Road routing: no pathfinding graphs in the scene.");
                    _buildFailed = true;
                    return false;
                }

                // Every point graph in the scene belongs to the vehicle side of the game
                // (NPCs walk on a Unity NavMesh instead), so index them all; NodeLink
                // connections between graphs are stored on the nodes and come along free.
                var nodes = new List<PointNode>();
                var ordinalByIndex = new Dictionary<int, int>();

                for (int g = 0; g < graphs.Length; g++)
                {
                    PointGraph pointGraph = null;
                    try { pointGraph = graphs[g] != null ? graphs[g].TryCast<PointGraph>() : null; }
                    catch { }
                    if (pointGraph == null) continue;

                    var graphNodes = pointGraph.nodes;
                    if (graphNodes == null) continue;

                    for (int i = 0; i < graphNodes.Length; i++)
                    {
                        PointNode node = graphNodes[i];
                        if (node == null) continue;
                        try
                        {
                            if (!node.Walkable) continue;
                            ordinalByIndex[node.NodeIndex] = nodes.Count;
                            nodes.Add(node);
                        }
                        catch
                        {
                            // an unreadable node is simply not part of the network
                        }
                    }
                }

                if (nodes.Count < 2)
                {
                    DriversMod.Verbose("Road routing: no walkable point nodes found.");
                    _buildFailed = true;
                    return false;
                }

                var pos = new Vector3[nodes.Count];
                var next = new int[nodes.Count][];
                var cost = new uint[nodes.Count][];
                var neighbourScratch = new List<int>();
                var costScratch = new List<uint>();

                for (int i = 0; i < nodes.Count; i++)
                {
                    PointNode node = nodes[i];
                    Int3 p = node.position;
                    pos[i] = new Vector3(p.x * 0.001f, p.y * 0.001f, p.z * 0.001f);

                    neighbourScratch.Clear();
                    costScratch.Clear();
                    try
                    {
                        var connections = node.connections;
                        if (connections != null)
                        {
                            for (int c = 0; c < connections.Length; c++)
                            {
                                Connection connection = connections[c];
                                GraphNode target = connection != null ? connection.node : null;
                                if (target == null) continue;
                                if (!ordinalByIndex.TryGetValue(target.NodeIndex, out int ordinal))
                                    continue;
                                neighbourScratch.Add(ordinal);
                                costScratch.Add(System.Math.Max(1u, connection.cost));
                            }
                        }
                    }
                    catch
                    {
                        // a node with unreadable connections becomes a dead end, not a crash
                    }
                    next[i] = neighbourScratch.ToArray();
                    cost[i] = costScratch.ToArray();
                }

                _pos = pos;
                _next = next;
                _cost = cost;
                _built = true;
                DriversMod.Log("Road routing ready: " + Describe() + ".");
                return true;
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Road routing unavailable: " + ex.Message);
                _buildFailed = true;
                return false;
            }
        }

        // ------------------------------------------------------------------ search

        private static int Nearest(Vector3 point)
        {
            int best = -1;
            float bestSqr = float.MaxValue;
            for (int i = 0; i < _pos.Length; i++)
            {
                float d = (_pos[i] - point).sqrMagnitude;
                if (d < bestSqr)
                {
                    bestSqr = d;
                    best = i;
                }
            }
            return best;
        }

        /// <summary>Plain Dijkstra; ~2000 nodes makes anything fancier pointless.</summary>
        private static int[] Dijkstra(int from, int to)
        {
            int n = _pos.Length;
            var dist = new double[n];
            var cameFrom = new int[n];
            var done = new bool[n];
            for (int i = 0; i < n; i++)
            {
                dist[i] = double.MaxValue;
                cameFrom[i] = -1;
            }
            dist[from] = 0;

            var heap = new MinHeap(n);
            heap.Push(from, 0);

            while (heap.Count > 0)
            {
                int u = heap.Pop();
                if (done[u]) continue;
                done[u] = true;
                if (u == to) return cameFrom;

                int[] neighbours = _next[u];
                uint[] costs = _cost[u];
                for (int i = 0; i < neighbours.Length; i++)
                {
                    int v = neighbours[i];
                    if (done[v]) continue;
                    double candidate = dist[u] + costs[i];
                    if (candidate < dist[v])
                    {
                        dist[v] = candidate;
                        cameFrom[v] = u;
                        heap.Push(v, candidate);
                    }
                }
            }
            return null;   // unreachable
        }

        /// <summary>Binary min-heap of (node, priority). Stale entries are skipped via done[].</summary>
        private sealed class MinHeap
        {
            private int[] _items;
            private double[] _priorities;
            public int Count { get; private set; }

            public MinHeap(int capacity)
            {
                _items = new int[System.Math.Max(4, capacity)];
                _priorities = new double[_items.Length];
            }

            public void Push(int item, double priority)
            {
                if (Count == _items.Length)
                {
                    Array.Resize(ref _items, Count * 2);
                    Array.Resize(ref _priorities, Count * 2);
                }
                int i = Count++;
                _items[i] = item;
                _priorities[i] = priority;
                while (i > 0)
                {
                    int parent = (i - 1) / 2;
                    if (_priorities[parent] <= _priorities[i]) break;
                    Swap(parent, i);
                    i = parent;
                }
            }

            public int Pop()
            {
                int top = _items[0];
                Count--;
                _items[0] = _items[Count];
                _priorities[0] = _priorities[Count];
                int i = 0;
                while (true)
                {
                    int left = 2 * i + 1, right = left + 1, smallest = i;
                    if (left < Count && _priorities[left] < _priorities[smallest]) smallest = left;
                    if (right < Count && _priorities[right] < _priorities[smallest]) smallest = right;
                    if (smallest == i) break;
                    Swap(smallest, i);
                    i = smallest;
                }
                return top;
            }

            private void Swap(int a, int b)
            {
                (_items[a], _items[b]) = (_items[b], _items[a]);
                (_priorities[a], _priorities[b]) = (_priorities[b], _priorities[a]);
            }
        }
    }
}

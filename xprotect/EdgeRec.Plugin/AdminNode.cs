using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using EdgeRec.Plugin.Ui;
using EdgeRec.Plugin.Views;
using VideoOS.Platform;
using VideoOS.Platform.Admin;

namespace EdgeRec.Plugin
{
    /// <summary>
    /// The EdgeRec part of the Management Client tree, under Devices (after Output):
    ///   EdgeRec           - every EdgeRec camera (overview page)
    ///     EdgeRec Axis    - a product: its cameras and camera app updates
    ///       Driveway South - a camera
    /// Products are items of the top node; cameras are child items of their product.
    /// </summary>
    internal static class EdgeRecTree
    {
        /// <summary>The top node's kind (kept from 0.7, when its items were the cameras).</summary>
        public static readonly Guid ProductKind = new Guid("b6d1a1f0-7c55-4c2e-9d0b-3a8f6e2c1d47");

        public static readonly Guid CameraKind = new Guid("e5c2a7d9-4b18-4f63-9a0e-7d3b1c8f5a62");

        private static Image _brand, _product, _camera;

        public static Image BrandIcon => _brand ?? (_brand = CardIcon(Color.FromArgb(0x2a, 0x78, 0xd6)));

        public static Image ProductIcon => _product ?? (_product = CardIcon(Color.FromArgb(0x52, 0x51, 0x4e)));

        public static Image CameraIcon => _camera ?? (_camera = CameraGlyph());

        public static List<ItemNode> Nodes()
        {
            var cameras = new ItemNode(CameraKind, ProductKind, "Camera", CameraIcon, "Cameras", CameraIcon, Category.Text, true, ItemsAllowed.Many,
                new CameraItemManager(), null);
            return new List<ItemNode>
            {
                new ItemNode(ProductKind, Guid.Empty, "EdgeRec Product", ProductIcon, "EdgeRec", BrandIcon, Category.Text, true, ItemsAllowed.Many,
                    new ProductItemManager(), new List<ItemNode> { cameras }, null, null, null, PlacementHint.Devices)
                {
                    SortKey = 1000, // after the built-in device kinds (Cameras ... Output)
                },
            };
        }

        public static OperationalState State(HealthLevel? level)
        {
            switch (level)
            {
                case HealthLevel.Good: return OperationalState.Ok;
                case HealthLevel.Warning: return OperationalState.Warning;
                case HealthLevel.Critical: return OperationalState.Error;
                case HealthLevel.Neutral: return OperationalState.Disabled;
                default: return OperationalState.Ok;
            }
        }

        /// <summary>An SD card, 16 x 16.</summary>
        private static Image CardIcon(Color color)
        {
            var bmp = new Bitmap(16, 16);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var card = new[] { new PointF(5, 1.5f), new PointF(13.5f, 1.5f), new PointF(13.5f, 14.5f), new PointF(2.5f, 14.5f), new PointF(2.5f, 4) };
                using (var fill = new SolidBrush(color)) g.FillPolygon(fill, card);
                using (var line = new Pen(Color.White, 1.2f)) for (float x = 6.5f; x <= 11.5f; x += 2.5f) g.DrawLine(line, x, 3.5f, x, 6.5f);
            }

            return bmp;
        }

        /// <summary>A camera body with a lens hood, 16 x 16.</summary>
        private static Image CameraGlyph()
        {
            var bmp = new Bitmap(16, 16);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var pen = new Pen(Color.FromArgb(0x52, 0x51, 0x4e), 1.3f) { LineJoin = LineJoin.Round })
                {
                    using (GraphicsPath body = Draw.Round(new RectangleF(1.5f, 4.5f, 9, 7), 1.5f)) g.DrawPath(pen, body);
                    g.DrawPolygon(pen, new[] { new PointF(10.5f, 7), new PointF(14.5f, 5), new PointF(14.5f, 11), new PointF(10.5f, 9) });
                }
            }

            return bmp;
        }
    }

    /// <summary>The top "EdgeRec" node: its page shows every EdgeRec camera; its items are the products.</summary>
    internal sealed class ProductItemManager : ItemManager
    {
        private ProductPage _detail;

        public override void Close()
        {
        }

        /// <summary>Called when the Management Client starts: reads the cameras in the background, so the pages open on data.</summary>
        public override void Init()
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    FleetSnapshot snapshot = Fleet.Load(null, false);
                    PageBase.Diagnostics?.Invoke("warm-up: " + snapshot.Cameras.Count + " camera(s) read in " + watch.ElapsedMilliseconds + " ms");
                }
                catch (Exception ex)
                {
                    PageBase.Diagnostics?.Invoke("warm-up failed: " + ex.Message);
                }
            });
        }

        public override string GetItemName() => "EdgeRec Product";

        public override bool IsContextMenuValid(string command) => false;

        public override List<Item> GetItems()
        {
            ServerId server = EnvironmentManager.Instance.MasterSite.ServerId;
            return EdgeRecProduct.All.Select(p => new Item(new FQID(server, Guid.Empty, p.Id, FolderType.No, EdgeRecTree.ProductKind), p.Name)).ToList();
        }

        public override List<Item> GetItems(Item parentItem) => GetItems();

        public override Item GetItem(FQID fqid) => GetItems().FirstOrDefault(i => i.FQID.ObjectId == fqid.ObjectId);

        public override ItemNodeUserControl GenerateOverviewUserControl() => new FleetOverview();

        public override UserControl GenerateDetailUserControl() => _detail = new ProductPage();

        public override void FillUserControl(Item item) => _detail?.ShowProduct(EdgeRecProduct.ById(item.FQID.ObjectId));

        public override void ClearUserControl() => _detail?.Clear();

        public override void ReleaseUserControl()
        {
            _detail?.Dispose();
            _detail = null;
        }

        public override bool ValidateAndSaveUserControl() => true;

        public override OperationalState GetOperationalState(Item item)
        {
            EdgeRecProduct product = EdgeRecProduct.ById(item.FQID.ObjectId);
            List<CameraStatus> cams = (Fleet.ListIfRead() ?? new List<FleetCamera>()).Where(c => c.Product == product).Select(c => Fleet.Cached(c.Id)).Where(c => c != null).ToList();
            if (cams.Any(c => c.Health == HealthLevel.Critical)) return OperationalState.Error;
            if (cams.Any(c => c.Health == HealthLevel.Warning)) return OperationalState.Warning;
            return OperationalState.Ok;
        }
    }

    /// <summary>The cameras under each product.</summary>
    internal sealed class CameraItemManager : ItemManager
    {
        private CameraPage _detail;

        public override void Init()
        {
        }

        public override void Close()
        {
        }

        public override string GetItemName() => "EdgeRec Camera";

        public override bool IsContextMenuValid(string command) => false;

        public override List<Item> GetItems() => Items(null);

        public override List<Item> GetItems(Item parentItem) => Items(parentItem == null ? null : EdgeRecProduct.ById(parentItem.FQID.ObjectId));

        public override Item GetItem(FQID fqid) => GetItems().FirstOrDefault(i => i.FQID.ObjectId == fqid.ObjectId);

        public override ItemNodeUserControl GenerateOverviewUserControl() => new ProductOverview();

        public override UserControl GenerateDetailUserControl() => _detail = new CameraPage();

        public override void FillUserControl(Item item) => _detail?.ShowCamera(item.FQID.ObjectId.ToString(), item.Name);

        public override void ClearUserControl() => _detail?.Clear();

        public override void ReleaseUserControl()
        {
            _detail?.Dispose();
            _detail = null;
        }

        public override bool ValidateAndSaveUserControl() => true;

        public override OperationalState GetOperationalState(Item item) => EdgeRecTree.State(Fleet.Cached(item.FQID.ObjectId.ToString())?.Health);

        public override string GetItemStatusDetails(Item item, string language)
        {
            CameraStatus c = Fleet.Cached(item.FQID.ObjectId.ToString());
            return c == null ? string.Empty : c.HealthText + (string.IsNullOrEmpty(c.HealthDetail) ? string.Empty : ": " + c.HealthDetail);
        }

        private static List<Item> Items(EdgeRecProduct product)
        {
            ServerId server = EnvironmentManager.Instance.MasterSite.ServerId;
            return Fleet.List()
                .Where(c => product == null || c.Product == product)
                .Select(c => new Item(new FQID(server, c.Product.Id, new Guid(c.Id), FolderType.No, EdgeRecTree.CameraKind), c.Name))
                .ToList();
        }
    }

    /// <summary>The EdgeRec node's page in the Management Client.</summary>
    internal sealed class FleetOverview : ItemNodeUserControl
    {
        private readonly FleetPage _page = new FleetPage();

        public FleetOverview()
        {
            Dock = DockStyle.Fill;
            Controls.Add(_page);
        }

        /// <summary>The host's size, never the page's content: the page scrolls inside it.</summary>
        public override Size GetPreferredSize(Size proposedSize) => Parent != null ? Parent.ClientSize : base.GetPreferredSize(proposedSize);

        protected override void OnParentChanged(EventArgs e)
        {
            base.OnParentChanged(e);
            if (Parent == null) return;
            AutoSize = false;
            Dock = DockStyle.Fill;
        }

        public override void Init(Item item)
        {
            PageBase.Diagnostics?.Invoke("FleetOverview: Init");
            _page.Reload(false);
        }

        public override void Close()
        {
        }
    }

    /// <summary>A product's "Cameras" group, if the Management Client shows one: the product page.</summary>
    internal sealed class ProductOverview : ItemNodeUserControl
    {
        private readonly ProductPage _page = new ProductPage();

        public ProductOverview()
        {
            Dock = DockStyle.Fill;
            Controls.Add(_page);
        }

        /// <summary>The host's size, never the page's content: the page scrolls inside it.</summary>
        public override Size GetPreferredSize(Size proposedSize) => Parent != null ? Parent.ClientSize : base.GetPreferredSize(proposedSize);

        protected override void OnParentChanged(EventArgs e)
        {
            base.OnParentChanged(e);
            if (Parent == null) return;
            AutoSize = false;
            Dock = DockStyle.Fill;
        }

        public override void Init(Item item) => _page.ShowProduct(item == null ? EdgeRecProduct.Axis : EdgeRecProduct.ById(item.FQID.ObjectId) ?? EdgeRecProduct.Axis);

        public override void Close()
        {
        }
    }
}

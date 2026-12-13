using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal sealed partial class MiniWindow
{
    private sealed class ElementList : ListBox
    {
        private readonly ToolTip tip;
        private int hover = -1, dragRow = -1;
        private Point down;
        private string help;
        internal event Action<int,bool> Toggle;
        internal event Action<int,int> Reorder;

        internal ElementList(ToolTip tip)
        {
            this.tip = tip;
            DrawMode = DrawMode.OwnerDrawFixed;
            BorderStyle = BorderStyle.None;
            IntegralHeight = false;
            AllowDrop = true;
            AccessibleName = "Overlay-Elemente. Leertaste: Sichtbarkeit. Strg+L: Sperre. Alt+Pfeiltasten: Reihenfolge.";
            ItemHeight = 40;
        }

        private int Logical(int value) { return value * DeviceDpi / 96; }
        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            ItemHeight = Math.Max(Logical(38),Font.Height+10);
        }

        private int ActionWidth { get { return Logical(33); } }
        private bool VisibleAction(int x) { return x < ClientSize.Width-ActionWidth; }
        private bool IsAction(int x) { return x >= ClientSize.Width-2*ActionWidth; }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if(e.Index < 0 || e.Index >= Items.Count) return;
            var element = (ThemeElement)Items[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0, contrast = SystemInformation.HighContrast;
            bool dark = BackColor.GetBrightness() < .5;
            Color background = selected ? (contrast ? SystemColors.Highlight : dark ? Color.FromArgb(46,59,75) : Color.FromArgb(220,233,248)) :
                e.Index == hover && !contrast ? (dark ? Color.FromArgb(42,45,50) : Color.FromArgb(241,245,250)) : BackColor;
            Color text = selected && contrast ? SystemColors.HighlightText : ForeColor;
            Color icons = contrast ? text : (element.Visible || selected ? Accent(BackColor) : DisabledColor(BackColor));
            using(var fill = new SolidBrush(BackColor)) e.Graphics.FillRectangle(fill,e.Bounds);
            RoundFill(e.Graphics,Rectangle.Inflate(e.Bounds,-1,-2),Logical(7),background);
            int center = e.Bounds.Top + e.Bounds.Height/2;
            int x = e.Bounds.Left + Logical(39);
            int size = Logical(14);
            var old = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using(var pen = new Pen(icons,Math.Max(1f,DeviceDpi/88f)))
            using(var grip = new SolidBrush(DisabledColor(background)))
            {
                for(int i=0;i<3;i++)
                    for(int j=0;j<2;j++)
                        e.Graphics.FillEllipse(grip,Logical(13+j*4),center+Logical(-5+i*4),Logical(2),Logical(2));
                DrawKind(e.Graphics,pen,new Rectangle(x-size/2,center-size/2,size,size),element.Kind);
                x = e.Bounds.Right-ActionWidth-ActionWidth/2;
                int half = size/2;
                e.Graphics.DrawEllipse(pen,x-half,center-half/2,size,half+1);
                e.Graphics.DrawEllipse(pen,x-2,center-2,4,4);
                if(!element.Visible) e.Graphics.DrawLine(pen,x-half,center+half,x+half,center-half);
                x = e.Bounds.Right-ActionWidth/2;
                e.Graphics.DrawRectangle(pen,x-half+1,center,Math.Max(3,size-2),half);
                e.Graphics.DrawArc(pen,x-half+3+(element.Locked?0:2),center-half,Math.Max(3,size-6),half+2,180,180);
            }
            e.Graphics.SmoothingMode = old;
            Rectangle name = new Rectangle(e.Bounds.Left+Logical(56),e.Bounds.Top,Math.Max(0,e.Bounds.Width-Logical(60)-2*ActionWidth),e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics,element.Name,Font,name,text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if((e.State & DrawItemState.Focus) != 0)
                ControlPaint.DrawBorder(e.Graphics,Rectangle.Inflate(e.Bounds,-3,-3),icons,ButtonBorderStyle.Solid);
        }

        private static void DrawKind(Graphics g,Pen pen,Rectangle b,ElementKind kind)
        {
            int x=b.Left+b.Width/2, y=b.Top+b.Height/2;
            switch(kind)
            {
                case ElementKind.Clock:
                    g.DrawEllipse(pen,b); g.DrawLine(pen,x,b.Top+3,x,y); g.DrawLine(pen,x,y,b.Right-3,y+2); break;
                case ElementKind.Date:
                    g.DrawRectangle(pen,b); g.DrawLine(pen,b.Left,b.Top+4,b.Right,b.Top+4); break;
                case ElementKind.Sensor:
                    g.DrawRectangle(pen,b); g.DrawLine(pen,b.Left+2,y,x,y-3); g.DrawLine(pen,x,y-3,b.Right-2,y+2); break;
                case ElementKind.Text:
                    g.DrawLine(pen,b.Left,b.Top,b.Right,b.Top); g.DrawLine(pen,x,b.Top,x,b.Bottom); break;
                case ElementKind.Icon:
                    g.DrawPolygon(pen,new[]{new Point(x,b.Top),new Point(b.Right,y),new Point(x,b.Bottom),new Point(b.Left,y)}); break;
                case ElementKind.Image:
                    g.DrawRectangle(pen,b); g.DrawLine(pen,b.Left+1,b.Bottom-1,x,y); g.DrawLine(pen,x,y,b.Right-1,b.Bottom-1); break;
                case ElementKind.Ellipse:
                    g.DrawEllipse(pen,b.Left,b.Top+2,b.Width,b.Height-4); break;
                case ElementKind.Line:
                    g.DrawLine(pen,b.Left,b.Bottom,b.Right,b.Top); break;
                default:
                    g.DrawRectangle(pen,b); break;
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if(e.Button != MouseButtons.Left) return;
            int index = IndexFromPoint(e.Location);
            if(index < 0 || index >= Items.Count) return;
            if(IsAction(e.X)) { if(Toggle != null) Toggle(index,VisibleAction(e.X)); return; }
            down = e.Location;
            dragRow = index;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int row = IndexFromPoint(e.Location);
            if(row!=hover)
            {
                int previous=hover;
                hover=row;
                if(previous>=0 && previous<Items.Count)Invalidate(GetItemRectangle(previous));
                if(row>=0 && row<Items.Count)Invalidate(GetItemRectangle(row));
            }
            string caption = row >= 0 && IsAction(e.X) ? (VisibleAction(e.X) ? "Sichtbarkeit umschalten" : "Sperren oder entsperren") :
                row >= 0 && e.X < Logical(26) ? "Zum Sortieren ziehen" : "";
            if(caption != help) { help=caption; tip.SetToolTip(this,caption); }
            if(e.Button != MouseButtons.Left || dragRow < 0) return;
            Size threshold = SystemInformation.DragSize;
            if(Math.Abs(e.X-down.X)*2 < threshold.Width && Math.Abs(e.Y-down.Y)*2 < threshold.Height) return;
            int source = dragRow;
            dragRow = -1;
            DoDragDrop(new RowDrag(this,source),DragDropEffects.Move);
        }

        protected override void OnMouseUp(MouseEventArgs e) { dragRow=-1; base.OnMouseUp(e); }
        protected override void OnMouseLeave(EventArgs e)
        {
            int previous=hover;
            hover=-1;
            if(previous>=0 && previous<Items.Count)Invalidate(GetItemRectangle(previous));
            base.OnMouseLeave(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if(SelectedIndex >= 0 && (e.KeyCode == Keys.Space || e.KeyData == (Keys.Control|Keys.L)))
            {
                if(Toggle != null) Toggle(SelectedIndex,e.KeyCode==Keys.Space);
                e.SuppressKeyPress=true;
            }
            else if(SelectedIndex >= 0 && e.Alt && (e.KeyCode==Keys.Up || e.KeyCode==Keys.Down))
            {
                if(Reorder != null) Reorder(SelectedIndex,SelectedIndex+(e.KeyCode==Keys.Up?-1:1));
                e.SuppressKeyPress=true;
            }
            base.OnKeyDown(e);
        }

        private sealed class RowDrag
        {
            internal readonly ElementList List;
            internal readonly int Index;
            internal RowDrag(ElementList list,int index) { List=list; Index=index; }
        }

        private RowDrag LocalDrag(DragEventArgs e)
        {
            var row=e.Data == null ? null : e.Data.GetData(typeof(RowDrag)) as RowDrag;
            return row != null && row.List == this ? row : null;
        }
        protected override void OnDragEnter(DragEventArgs e) { OnDragOver(e); }
        protected override void OnDragOver(DragEventArgs e)
        {
            e.Effect = LocalDrag(e) == null ? DragDropEffects.None : DragDropEffects.Move;
            if(e.Effect == DragDropEffects.None) return;
            int y=PointToClient(new Point(e.X,e.Y)).Y;
            if(y < ItemHeight/2 && TopIndex > 0) TopIndex--;
            else if(y > ClientSize.Height-ItemHeight/2 && TopIndex+Math.Max(1,ClientSize.Height/ItemHeight) < Items.Count) TopIndex++;
        }
        protected override void OnDragDrop(DragEventArgs e)
        {
            var row=LocalDrag(e);
            if(row == null || Items.Count==0 || Reorder==null) return;
            int target=IndexFromPoint(PointToClient(new Point(e.X,e.Y)));
            Reorder(row.Index,target<0?Items.Count-1:target);
        }
    }
}

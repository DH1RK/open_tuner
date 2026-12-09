using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using static System.Net.Mime.MediaTypeNames;

namespace opentuner.Utilities
{
    public class DynamicPropertyItem : DynamicPropertyInterface
    {
        private delegate void UpdateLabelDelegate(Label Lbl, Object obj);
        private delegate void UpdateLabelColorDelegate(Label Lbl, Color Col);

        protected GroupBox _parent;
        protected string _key;
        protected string _title;
        protected string _value;
        protected Label _titleLabel;
        private Label _valueLabel;

        ToolTip _toolTip = new ToolTip();

        public ContextMenuStrip ContextMenu
        {
            get { return _valueLabel.ContextMenuStrip;  }
            set 
            { 
                
                _valueLabel.ContextMenuStrip = value; 
                if (value != null )
                {
                    _toolTip.ShowAlways = true;
                    _toolTip.SetToolTip(_valueLabel, "Right Click for Options");
                }
            }
        }

        public override string Key
        {
            get { return _key; }
            set { _key = value; }
        }

        public override string LastValue { get => _value; }

        // height of the property row
        private const int ItemHeight = 20;

        // Width of the title column in pixels, 0 = half of the group as usual. A group can make it only as wide as its longest
        // title (DynamicPropertyGroup.UseCompactTitles) so the value gets the room.
        private int _compact_title_width = 0;

        public string TitleText => _title + " :";

        public void SetCompactTitleWidth(int width)
        {
            _compact_title_width = width;
            if (_titleLabel != null)
                _parent_Resize(this, EventArgs.Empty);
        }

        private int TitleWidth()
        {
            int half = _parent.Width / 2 - 5;
            return _compact_title_width > 0 ? Math.Min(_compact_title_width, half) : half;
        }

        private void UpdateLabel(Label Lbl, Object obj)
        {

            if (Lbl == null)
                return;

            if (obj == null)
                return;

            if (Lbl.InvokeRequired)
            {
                UpdateLabelDelegate ulb = new UpdateLabelDelegate(UpdateLabel);
                try
                {
                    Lbl.Invoke(ulb, new object[] { Lbl, obj });
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is ObjectDisposedException || ex is System.ComponentModel.InvalidAsynchronousStateException)
                {
                    // Control's window/thread was torn down between the InvokeRequired check and
                    // the Invoke call (e.g. shutdown/disconnect racing a background status update)
                    // - the UI going away makes this update moot, not a real error.
                }
            }
            else
            {
                Lbl.Text = obj.ToString();
                _value = obj.ToString();
            }

        }

        private void UpdateColor(Label Lbl, Color Col)
        {

            if (Lbl == null)
                return;

            if (Lbl.InvokeRequired)
            {
                UpdateLabelColorDelegate ulb = new UpdateLabelColorDelegate(UpdateColor);
                try
                {
                    Lbl.Invoke(ulb, new object[] { Lbl, Col });
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is ObjectDisposedException || ex is System.ComponentModel.InvalidAsynchronousStateException)
                {
                }
            }
            else
            {
                Lbl.BackColor = Col;
            }

        }


        public override void UpdateValue(string Value)
        {
            UpdateLabel(_valueLabel, Value);
        }

        // Value text in bold, the title label stays regular. Call from the UI thread (while building).
        public void SetValueBold()
        {
            // Segoe UI Bold: the group font (Segoe UI Semibold) has no bold style, so asking it for bold looked like before
            _valueLabel.Font = new System.Drawing.Font("Segoe UI", _valueLabel.Font.SizeInPoints, FontStyle.Bold, System.Drawing.GraphicsUnit.Point);
        }

        // Text colour of the value (not the background). Call from the UI thread (while building).
        public void SetValueTextColor(Color color)
        {
            _valueLabel.ForeColor = color;
        }

        private Color _normal_text_color = Color.Empty;
        private Color _last_text_color = Color.Empty;

        // Changes the text colour of the value while running (any thread); Color.Empty = back to the colour it had before.
        public override void UpdateValueTextColor(Color color)
        {
            Label label = _valueLabel;
            if (label == null || color == _last_text_color)
                return;
            _last_text_color = color;

            Action apply = () =>
            {
                if (_normal_text_color.IsEmpty)
                    _normal_text_color = label.ForeColor;
                label.ForeColor = color.IsEmpty ? _normal_text_color : color;
            };

            if (label.InvokeRequired)
            {
                try
                {
                    label.Invoke(apply);
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is ObjectDisposedException || ex is System.ComponentModel.InvalidAsynchronousStateException)
                {
                    // the control is going away: nothing to colour
                }
            }
            else
            {
                apply();
            }
        }

        public DynamicPropertyItem(GroupBox Group, string Key, string Title)
        {
            InitComponents(Group, Key, Title, Color.Transparent);
        }

        public DynamicPropertyItem(GroupBox Group, string Key, string Title, System.Drawing.Color color)
        {
            InitComponents(Group, Key, Title, color);
        }

        protected virtual void  InitComponents(GroupBox Group, string Key, string Title, System.Drawing.Color Color)
        {
            _parent = Group;
            _key = Key;
            _title = Title;

            _parent.Resize += _parent_Resize;

            // create controls
            _titleLabel = new Label();
            _titleLabel.Text = _title + " :";
            //_titleLabel.BorderStyle = BorderStyle.FixedSingle;
            _titleLabel.AutoSize = false;
            _titleLabel.Width = _parent.Width / 2 - 5;
            _titleLabel.BackColor = Color.Transparent;

            _titleLabel.Height = ItemHeight;

            using (Graphics g = _titleLabel.CreateGraphics())
            {
                SizeF textSize = g.MeasureString("Hyq", _titleLabel.Font);
                _titleLabel.Height = 2 + (int)Math.Ceiling(textSize.Height);
            }

            _titleLabel.Left = 5;
            _titleLabel.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;


            if (_parent.Controls.Count < 2)
                _titleLabel.Top = _titleLabel.Height + 10;
            else
                _titleLabel.Top = _parent.Controls[_parent.Controls.Count - 1].Top + _parent.Controls[_parent.Controls.Count - 1].Height + 5;

            _valueLabel = new Label();
            _valueLabel.Text = "";
            //_valueLabel.BorderStyle = BorderStyle.FixedSingle;
            // only as wide as the text, so that a status colour (Demod State, TS status) lies behind the text only
            _valueLabel.AutoSize = true;
            _valueLabel.Padding = new Padding(ValuePadding, 1, ValuePadding, 1);
            _valueLabel.Margin = Padding.Empty;
            _valueLabel.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;
            _valueLabel.SizeChanged += (s, e) => PlaceValueLabel();
            PlaceValueLabel();
            // the value in the colour of its label; only on a coloured background (a status colour) it is black
            _valueLabel.BackColor = Color == System.Drawing.Color.Bisque ? System.Drawing.Color.Transparent : Color;
            // (ResetForeColor: the colour comes from the parent like the one of the title label; the title label has no
            // parent yet here, so its ForeColor could not be copied)
            _valueLabel.BackColorChanged += (s, e) => SetValueForeColor();
            SetValueForeColor();
            _valueLabel.Name = _key;
            _valueLabel.Tag = _parent.Tag;

            _parent.Controls.Add(_titleLabel);
            _parent.Controls.Add(_valueLabel);
        }


        private void SetValueForeColor()
        {
            if (_valueLabel.BackColor.A == 0)
                _valueLabel.ResetForeColor();
            else
                _valueLabel.ForeColor = System.Drawing.Color.Black;
        }

        protected virtual void _parent_Resize(object sender, EventArgs e)
        {
            _titleLabel.Width = TitleWidth();
            PlaceValueLabel();
        }

        private const int ValuePadding = 3;

        // Left of the text where the value started before (the padding lies left of it), centred on the title label; as
        // wide as the text, but not wider than the group.
        private void PlaceValueLabel()
        {
            int left = _titleLabel.Left + _titleLabel.Width + 5 - ValuePadding;
            _valueLabel.MaximumSize = new Size(Math.Max(10, _parent.Width - left - 2), _titleLabel.Height);
            _valueLabel.Left = left;
            _valueLabel.Top = _titleLabel.Top + (_titleLabel.Height - _valueLabel.Height) / 2;
        }

        public override void UpdateColor(Color Col)
        {
            UpdateColor(_valueLabel, Col);
        }

        public override void UpdateMuteButtonColor(Color Col)
        {
            throw new NotImplementedException();
        }

        public override void UpdateRecordButtonColor(Color Col)
        {
            throw new NotImplementedException();
        }

        public override void UpdateStreamButtonColor(Color Col)
        {
            throw new NotImplementedException();
        }

        public override void ShowNotice(string text)
        {
            throw new NotImplementedException();
        }
    }
}

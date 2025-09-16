namespace AmiumEditor
{
    partial class AmiumEditorForm
    {
        /// <summary>
        ///  Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        ///  Clean up any resources being used.
        /// </summary>
        /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        /// <summary>
        ///  Required method for Designer support - do not modify
        ///  the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
            components = new System.ComponentModel.Container();
            System.ComponentModel.ComponentResourceManager resources = new System.ComponentModel.ComponentResourceManager(typeof(AmiumEditorForm));
            tableLayoutPanel1 = new TableLayoutPanel();
            ProjectTree = new TreeView();
            Editor = new ScintillaNET.Scintilla();
            imageList1 = new ImageList(components);
            tableLayoutPanel1.SuspendLayout();
            SuspendLayout();
            // 
            // tableLayoutPanel1
            // 
            tableLayoutPanel1.ColumnCount = 4;
            tableLayoutPanel1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200F));
            tableLayoutPanel1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40F));
            tableLayoutPanel1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            tableLayoutPanel1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 20F));
            tableLayoutPanel1.Controls.Add(ProjectTree, 0, 2);
            tableLayoutPanel1.Controls.Add(Editor, 2, 2);
            tableLayoutPanel1.Dock = DockStyle.Fill;
            tableLayoutPanel1.Location = new Point(0, 0);
            tableLayoutPanel1.Name = "tableLayoutPanel1";
            tableLayoutPanel1.RowCount = 5;
            tableLayoutPanel1.RowStyles.Add(new RowStyle(SizeType.Absolute, 60F));
            tableLayoutPanel1.RowStyles.Add(new RowStyle(SizeType.Absolute, 5F));
            tableLayoutPanel1.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            tableLayoutPanel1.RowStyles.Add(new RowStyle(SizeType.Absolute, 145F));
            tableLayoutPanel1.RowStyles.Add(new RowStyle(SizeType.Absolute, 8F));
            tableLayoutPanel1.Size = new Size(1128, 640);
            tableLayoutPanel1.TabIndex = 0;
            // 
            // ProjectTree
            // 
            ProjectTree.Dock = DockStyle.Fill;
            ProjectTree.Location = new Point(3, 68);
            ProjectTree.Name = "ProjectTree";
            ProjectTree.Size = new Size(194, 416);
            ProjectTree.TabIndex = 0;
            ProjectTree.NodeMouseClick += TreeProject_NodeMouseDoubleClick;
            // 
            // Editor
            // 
            Editor.AutocompleteListSelectedBackColor = Color.FromArgb(0, 120, 215);
            Editor.Dock = DockStyle.Fill;
            Editor.LexerName = null;
            Editor.Location = new Point(243, 68);
            Editor.Name = "Editor";
            Editor.ScrollWidth = 49;
            Editor.Size = new Size(862, 416);
            Editor.TabIndex = 1;
            Editor.Text = "scintilla1";
            // 
            // imageList1
            // 
            imageList1.ColorDepth = ColorDepth.Depth32Bit;
            imageList1.ImageStream = (ImageListStreamer)resources.GetObject("imageList1.ImageStream");
            imageList1.TransparentColor = Color.Transparent;
            imageList1.Images.SetKeyName(0, "play-black-triangle-interface-symbol-for-multimedia_icon-icons.com_72958.png");
            imageList1.Images.SetKeyName(1, "folderorange_93318.png");
            imageList1.Images.SetKeyName(2, "foldergrey_93178.png");
            imageList1.Images.SetKeyName(3, "sharp_c_icon_211998.png");
            // 
            // AmiumEditorForm
            // 
            AutoScaleDimensions = new SizeF(7F, 15F);
            AutoScaleMode = AutoScaleMode.Font;
            BackColor = Color.White;
            ClientSize = new Size(1128, 640);
            Controls.Add(tableLayoutPanel1);
            Name = "AmiumEditorForm";
            Text = "Form1";
            tableLayoutPanel1.ResumeLayout(false);
            ResumeLayout(false);
        }

        #endregion

        private TableLayoutPanel tableLayoutPanel1;
        private TreeView ProjectTree;
        private ScintillaNET.Scintilla Editor;
        private ImageList imageList1;
    }
}

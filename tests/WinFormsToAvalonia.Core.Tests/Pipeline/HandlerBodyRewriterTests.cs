using WinFormsToAvalonia.Core.Mapping;
using WinFormsToAvalonia.Core.Model;
using WinFormsToAvalonia.Core.Pipeline;
using Xunit;

namespace WinFormsToAvalonia.Core.Tests.Pipeline;

public class HandlerBodyRewriterTests
{
    private static readonly HandlerBodyRewriter Rewriter = new(new ControlMappingRegistry());

    // ---- View target: the control fields still exist -------------------------------------

    [Fact]
    public void RewriteForView_ProjectStringResource_ReadsTheGeneratedClass()
    {
        var form = FormWith(("statusLabel", "Label"));
        var rewriter = new HandlerBodyRewriter(new ControlMappingRegistry())
        {
            ProjectStrings = new ProjectStringResources(
                "Out.Properties.Resources", new HashSet<string>(["Greeting"], StringComparer.Ordinal)),
        };

        var result = rewriter.RewriteForView(
            """
            this.statusLabel.Text = Properties.Resources.Greeting + "!";
            this.statusLabel.Text = global::App.Properties.Resources.Greeting;
            this.statusLabel.Text = Properties.Resources.logo.ToString();
            """,
            form);

        // An image entry is not a string, so the third statement ends the prefix.
        Assert.Equal(
            [
                "statusLabel.Text = Out.Properties.Resources.Greeting + \"!\";",
                "statusLabel.Text = Out.Properties.Resources.Greeting;",
            ],
            result.MigratedStatements);
        Assert.False(result.IsComplete);
    }

    [Fact]
    public void RewriteForView_ProjectSettings_ReadAssignAndSaveOnTheGeneratedClass()
    {
        var form = FormWith(("nameBox", "TextBox"));
        var rewriter = new HandlerBodyRewriter(new ControlMappingRegistry())
        {
            ProjectSettings = new ProjectSettingsAccess(
                "Out.Properties.Settings.Default",
                new HashSet<string>(["UserName", "Url"], StringComparer.Ordinal),
                new HashSet<string>(["UserName"], StringComparer.Ordinal)),
        };

        var result = rewriter.RewriteForView(
            """
            this.nameBox.Text = Properties.Settings.Default.Url;
            Properties.Settings.Default.UserName = this.nameBox.Text;
            global::App.Properties.Settings.Default.Save();
            Properties.Settings.Default.Url = "x";
            """,
            form);

        // Url is application-scoped: readable, never assignable.
        Assert.Equal(
            [
                "nameBox.Text = Out.Properties.Settings.Default.Url;",
                "Out.Properties.Settings.Default.UserName = (nameBox.Text ?? string.Empty);",
                "Out.Properties.Settings.Default.Save();",
            ],
            result.MigratedStatements);
        Assert.False(result.IsComplete);
    }

    [Fact]
    public void RewriteForView_ProjectSettings_UnknownSettingOrMethod_IsNotTranslated()
    {
        var form = FormWith(("nameBox", "TextBox"));
        var rewriter = new HandlerBodyRewriter(new ControlMappingRegistry())
        {
            ProjectSettings = new ProjectSettingsAccess(
                "Out.Properties.Settings.Default",
                new HashSet<string>(["UserName"], StringComparer.Ordinal),
                new HashSet<string>(["UserName"], StringComparer.Ordinal)),
        };

        Assert.Empty(rewriter.RewriteForView("this.nameBox.Text = Properties.Settings.Default.Accent;", form).MigratedStatements);
        Assert.Empty(rewriter.RewriteForView("Properties.Settings.Default.Upgrade();", form).MigratedStatements);
    }

    [Fact]
    public void RewriteForView_IncrementOfACarriedField_IsTranslated()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            pageNumber++;
            --this.pageNumber;
            otherField++;
            """,
            form,
            promotedFields: new HashSet<string>(["pageNumber"], StringComparer.Ordinal));

        // A field this run does not carry over is not something the View has.
        Assert.Equal(["pageNumber++;", "--pageNumber;"], result.MigratedStatements);
        Assert.False(result.IsComplete);
    }

    [Fact]
    public void RewriteForView_ProjectStringResource_WithoutTheGeneratedClass_IsNotTranslated()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView("this.statusLabel.Text = Properties.Resources.Greeting;", form);

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_BindablePropertyAssignment_BecomesTheAvaloniaProperty()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView("this.statusLabel.Text = \"Done\";", form);

        Assert.Equal(["statusLabel.Text = \"Done\";"], result.MigratedStatements);
        Assert.True(result.IsComplete);
        Assert.Equal("", result.RemainingBody);
    }

    [Fact]
    public void RewriteForView_PropertyNamesThatDiffer_AreTranslated()
    {
        var form = FormWith(("okButton", "Button"), ("agreeCheckBox", "CheckBox"), ("panel1", "Panel"));

        var result = Rewriter.RewriteForView(
            """
            this.okButton.Text = "Go";
            this.agreeCheckBox.Checked = true;
            this.okButton.Enabled = false;
            """,
            form);

        Assert.Equal(
            [
                "okButton.Content = \"Go\";",
                "agreeCheckBox.IsChecked = true;",
                "okButton.IsEnabled = false;",
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// Reads are null-guarded, writes are not: Avalonia's string properties are `string?` while
    /// WinForms' never return null, so `?? string.Empty` is both the faithful translation and
    /// what keeps the generated project free of CS8604.
    /// </summary>
    [Fact]
    public void RewriteForView_ReadsOfControlPropertiesInsideTheExpression_AreTranslatedAndNullGuarded()
    {
        var form = FormWith(("counterLabel", "Label"));

        var result = Rewriter.RewriteForView(
            "this.counterLabel.Text = (int.Parse(this.counterLabel.Text) + 1).ToString();", form);

        Assert.Equal(
            ["counterLabel.Text = (int.Parse((counterLabel.Text ?? string.Empty)) + 1).ToString();"],
            result.MigratedStatements);
    }

    /// <summary>
    /// WinForms' <c>CheckBox.Checked</c> is a <c>bool</c>; Avalonia's <c>IsChecked</c> is a
    /// <c>bool?</c>. A read has to come out as the type the original expression had, or the
    /// generated project does not compile - <c>if (checkBox1.IsChecked)</c> is a CS0266. Writing
    /// needs no such thing, since a <c>bool</c> goes into a <c>bool?</c> unaided.
    /// </summary>
    [Fact]
    public void RewriteForView_NullableAvaloniaProperty_IsCoalescedOnReadButNotOnWrite()
    {
        var form = FormWith(("agreeCheckBox", "CheckBox"), ("otherCheckBox", "CheckBox"));

        var result = Rewriter.RewriteForView("this.agreeCheckBox.Checked = this.otherCheckBox.Checked;", form);

        Assert.Equal(["agreeCheckBox.IsChecked = (otherCheckBox.IsChecked ?? false);"], result.MigratedStatements);
    }

    /// <summary>
    /// A three-state CheckBox reports Indeterminate as <c>Checked == true</c>, and no coalescing
    /// of Avalonia's <c>bool?</c> says that - so the read is refused rather than quietly inverted.
    /// </summary>
    [Fact]
    public void RewriteForView_ThreeStateCheckBox_RefusesTheRead()
    {
        var form = FormWith(("agreeCheckBox", "CheckBox"), ("statusLabel", "Label"));
        form.Controls["agreeCheckBox"].Properties["ThreeState"] = new PropertyValue.Literal(true);

        var result = Rewriter.RewriteForView(
            "if (this.agreeCheckBox.Checked) { this.statusLabel.Text = \"on\"; }", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A Button's <c>Text</c> becomes <c>Content</c>, which is an <c>object?</c> - reading one
    /// into a string is a CS0266 in the generated project unless the read says how.
    /// </summary>
    [Fact]
    public void RewriteForView_ObjectTypedAvaloniaProperty_IsReadAsAString()
    {
        var form = FormWith(("goButton", "Button"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView("this.statusLabel.Text = this.goButton.Text;", form);

        Assert.Equal(
            ["statusLabel.Text = (goButton.Content as string ?? string.Empty);"],
            result.MigratedStatements);
    }

    /// <summary>
    /// Every type in BindablePropertyCatalog is a plain BCL type, so a member hanging off one is
    /// ordinary .NET rather than a WinForms API - and the receiver is still null-guarded.
    /// </summary>
    [Fact]
    public void RewriteForView_MemberOfAControlProperty_IsTranslated()
    {
        var form = FormWith(("statusLabel", "Label"), ("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView("this.statusLabel.Text = this.nameTextBox.Text.Trim();", form);

        Assert.Equal(
            ["statusLabel.Text = (nameTextBox.Text ?? string.Empty).Trim();"],
            result.MigratedStatements);
    }

    /// <summary>A property outside the catalog gives no safe receiver, so the chain stops.</summary>
    [Fact]
    public void RewriteForView_MemberOfANonCatalogProperty_IsNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"), ("treeView1", "TreeView"));

        var result = Rewriter.RewriteForView("this.statusLabel.Text = this.treeView1.Nodes.Count.ToString();", form);

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_BareFieldReferenceWithoutThis_ResolvesTheSameWay()
    {
        var form = FormWith(("nameTextBox", "TextBox"), ("greetingLabel", "Label"));

        var result = Rewriter.RewriteForView("greetingLabel.Text = \"Hello, \" + nameTextBox.Text;", form);

        Assert.Equal(
            ["greetingLabel.Text = \"Hello, \" + (nameTextBox.Text ?? string.Empty);"],
            result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_InterpolatedString_TranslatesEveryHoleAndKeepsTheText()
    {
        var form = FormWith(("statusLabel", "Label"), ("amountUpDown", "NumericUpDown"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = $\"Amount: {this.amountUpDown.Value}\";", form);

        Assert.Equal(["statusLabel.Text = $\"Amount: {amountUpDown.Value}\";"], result.MigratedStatements);
    }

    /// <summary>Alignment and format clauses are plain .NET and must survive untouched.</summary>
    [Fact]
    public void RewriteForView_InterpolationWithAlignmentAndFormat_KeepsBothClauses()
    {
        var form = FormWith(("statusLabel", "Label"), ("amountUpDown", "NumericUpDown"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = $\"[{this.amountUpDown.Value,8:N2}]\";", form);

        Assert.Equal(["statusLabel.Text = $\"[{amountUpDown.Value,8:N2}]\";"], result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_InterpolatedStringReadingAStringProperty_NullGuardsTheHole()
    {
        var form = FormWith(("statusLabel", "Label"), ("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = $\"Hi {this.nameTextBox.Text}\";", form);

        Assert.Equal(
            ["statusLabel.Text = $\"Hi {(nameTextBox.Text ?? string.Empty)}\";"],
            result.MigratedStatements);
    }

    /// <summary>One un-translatable hole rejects the whole string - a half-converted message is worse than none.</summary>
    [Fact]
    public void RewriteForView_InterpolationWithAnUntranslatableHole_IsNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"), ("treeView1", "TreeView"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = $\"Nodes: {this.treeView1.Nodes.Count}\";", form);

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_InterpolatedStringWithEscapedBraces_KeepsThemVerbatim()
    {
        var form = FormWith(("statusLabel", "Label"), ("amountUpDown", "NumericUpDown"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = $\"{{literal}} {this.amountUpDown.Value}\";", form);

        Assert.Equal(["statusLabel.Text = $\"{{literal}} {amountUpDown.Value}\";"], result.MigratedStatements);
    }

    [Theory]
    [InlineData("this.Close();", "Close();")]
    [InlineData("Close();", "Close();")]
    [InlineData("this.Hide();", "IsVisible = false;")]
    [InlineData("this.Show();", "Show();")]
    public void RewriteForView_FormLifetimeCalls_BecomeTheirWindowEquivalents(string original, string expected)
    {
        var result = Rewriter.RewriteForView(original, FormWith());

        Assert.Equal([expected], result.MigratedStatements);
    }

    /// <summary>Zero-argument control methods with an exact Avalonia equivalent.</summary>
    [Theory]
    [InlineData("TextBox", "Focus", "nameTextBox.Focus();")]
    [InlineData("TextBox", "Select", "nameTextBox.Focus();")]
    [InlineData("TextBox", "Clear", "nameTextBox.Clear();")]
    [InlineData("TextBox", "SelectAll", "nameTextBox.SelectAll();")]
    [InlineData("TextBox", "Invalidate", "nameTextBox.InvalidateVisual();")]
    [InlineData("TextBox", "Refresh", "nameTextBox.InvalidateVisual();")]
    [InlineData("Label", "Hide", "nameTextBox.IsVisible = false;")]
    public void RewriteForView_ControlMethodWithAnExactEquivalent_IsTranslated(
        string typeName, string methodName, string expected)
    {
        var form = FormWith(("nameTextBox", typeName));

        var result = Rewriter.RewriteForView($"this.nameTextBox.{methodName}();", form);

        Assert.Equal([expected], result.MigratedStatements);
    }

    /// <summary>
    /// A container whose Paint moved onto a paint layer: repainting the container itself would
    /// re-render only its own chrome, so the call follows the drawing - for a control and for the
    /// Form's own bare <c>Invalidate()</c> alike.
    /// </summary>
    [Theory]
    [InlineData("this.groupBox1.Invalidate();", "groupBox1PaintLayer.InvalidateVisual();")]
    [InlineData("groupBox1.Refresh();", "groupBox1PaintLayer.InvalidateVisual();")]
    [InlineData("Invalidate();", "mainFormPaintLayer.InvalidateVisual();")]
    [InlineData("this.Refresh();", "mainFormPaintLayer.InvalidateVisual();")]
    public void RewriteForView_InvalidateOnAPaintLayeredContainer_RepaintsTheLayer(string original, string expected)
    {
        var form = FormWith(("groupBox1", "GroupBox"), ("groupBox1PaintLayer", "Panel"), ("mainFormPaintLayer", "Panel"));
        form.PaintLayers["groupBox1"] = "groupBox1PaintLayer";
        form.PaintLayers[""] = "mainFormPaintLayer";

        var result = Rewriter.RewriteForView(original, form);

        Assert.Equal([expected], result.MigratedStatements);
    }

    /// <summary>
    /// A control the handler creates is the bare Avalonia element; its initializer members are the
    /// property writes they stand for, and it may be handed to the View's own Canvas.
    /// </summary>
    [Fact]
    public void RewriteForView_RuntimeCreatedButton_IsCreatedPositionedAndAdded()
    {
        var result = Rewriter.RewriteForView(
            "var b = new Button { Text = \"Go\" };\n"
            + "b.Location = new Point(10, 20);\n"
            + "b.Size = new System.Drawing.Size(75, 23);\n"
            + "b.Enabled = false;\n"
            + "this.Controls.Add(b);",
            FormWith());

        Assert.True(result.IsComplete, result.RemainingBody);
        Assert.Equal(
            [
                "var b = new Button();\nb.Content = \"Go\";",
                "Canvas.SetLeft(b, 10);\nCanvas.SetTop(b, 20);",
                "b.Width = 75;\nb.Height = 23;",
                "b.IsEnabled = false;",
                "((Canvas)Content!).Children.Add(b);",
            ],
            result.MigratedStatements);
    }

    /// <summary>A Panel that stayed a Canvas takes children; a runtime Panel does too.</summary>
    [Fact]
    public void RewriteForView_RuntimeControlAddedToAPanel_GoesIntoItsChildren()
    {
        var result = Rewriter.RewriteForView(
            "var inner = new Panel();\nvar l = new Label();\ninner.Controls.Add(l);\npanel1.Controls.Add(inner);\npanel1.Controls.Remove(inner);",
            FormWith(("panel1", "Panel")));

        Assert.True(result.IsComplete, result.RemainingBody);
        Assert.Equal("inner.Children.Add(l);", result.MigratedStatements[2]);
        Assert.Equal("panel1.Children.Add(inner);", result.MigratedStatements[3]);
        Assert.Equal("panel1.Children.Remove(inner);", result.MigratedStatements[4]);
    }

    /// <summary>
    /// FormatUtility's shape: a status label held in a field, created in Load and added to the
    /// strip through an array. The field may already have a parent, so it is detached first.
    /// </summary>
    [Fact]
    public void RewriteForView_RuntimeControlFieldAddedToAStatusStrip_IsCreatedAndAdded()
    {
        var form = FormWith(("StatusBar", "StatusStrip"));
        form.RuntimeControls["label"] = new ControlModel { FieldName = "label", ClrTypeName = "ToolStripStatusLabel" };

        var result = Rewriter.RewriteForView(
            "label = new ToolStripStatusLabel();\nToolStripItem[] items = { label };\nthis.StatusBar.Items.AddRange(items);\nlabel.Text = \"ready\";",
            form);

        Assert.True(result.IsComplete, result.RemainingBody);
        Assert.Equal(
            [
                "label = new TextBlock();",
                "Control[] items = { label };",
                "(label.Parent as Panel)?.Children.Remove(label);\nStatusBar.Children.AddRange(items);",
                "label.Text = \"ready\";",
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// A designer control already has a parent - Avalonia throws where WinForms re-parented - and a
    /// ToolStripItem is not a control a Canvas can hold.
    /// </summary>
    [Theory]
    [InlineData("this.Controls.Add(button1);")]
    [InlineData("var s = new ToolStripStatusLabel();\nthis.Controls.Add(s);")]
    [InlineData("var b = new Button();\nStatusBar.Items.Add(b);")]
    [InlineData("var b = new Button(\"x\");")]
    [InlineData("var b = new Button { Text = \"x\", Dock = DockStyle.Fill };")]
    public void RewriteForView_UnprovableRuntimeControlShapes_StopTheHandler(string body)
    {
        var form = FormWith(("button1", "Button"), ("StatusBar", "StatusStrip"));

        var result = Rewriter.RewriteForView(body, form);

        Assert.False(result.IsComplete);
    }

    /// <summary>Moving a designer control on the Canvas it sits on is the Canvas attached properties.</summary>
    [Fact]
    public void RewriteForView_DesignerControlLocation_SetsCanvasPosition()
    {
        var result = Rewriter.RewriteForView(
            "button1.Left = 12;\nthis.button1.Top = 5;",
            FormWith(("button1", "Button")));

        Assert.Equal(["Canvas.SetLeft(button1, 12);", "Canvas.SetTop(button1, 5);"], result.MigratedStatements);
    }

    /// <summary>Without a paint layer a bare <c>Invalidate()</c> names nothing the View can repaint.</summary>
    [Fact]
    public void RewriteForView_BareInvalidateWithoutAPaintLayer_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView("Invalidate();", FormWith());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>`Clear` is a TextBox method; a Label has no such thing.</summary>
    [Fact]
    public void RewriteForView_TypeSpecificMethodOnTheWrongControl_IsNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView("this.statusLabel.Clear();", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>A method with arguments is outside this table, which is zero-argument only.</summary>
    [Fact]
    public void RewriteForView_ControlMethodWithArguments_IsNotMigrated()
    {
        var form = FormWith(("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView("this.nameTextBox.Select(0, 3);", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// RichTextBoxFallback derives from Avalonia's TextBox, so Clear() is a known fact - the same
    /// rule that lets its Text be written.
    /// </summary>
    [Fact]
    public void RewriteForView_MethodOnAFallbackThatExposesIt_IsTranslated()
    {
        var form = FormWith(("notesRichTextBox", "RichTextBox"));

        var result = Rewriter.RewriteForView("this.notesRichTextBox.Clear();", form);

        Assert.Equal(["notesRichTextBox.Clear();"], result.MigratedStatements);
    }

    /// <summary>A component is not a control; nothing about it carries over.</summary>
    [Fact]
    public void RewriteForView_MethodOnANonVisualComponent_IsNotMigrated()
    {
        var form = FormWith(("clockTimer", "Timer"));

        var result = Rewriter.RewriteForView("this.clockTimer.Refresh();", form);

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_ApplicationExit_GoesThroughTheDesktopLifetime()
    {
        var result = Rewriter.RewriteForView("Application.Exit();", FormWith());

        Assert.Equal(
            ["(Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();"],
            result.MigratedStatements);
        Assert.Contains("Avalonia.Controls.ApplicationLifetimes", result.RequiredUsings);
    }

    [Fact]
    public void RewriteForView_MessageBoxShow_BecomesAnAwaitedFallbackDialog()
    {
        var result = Rewriter.RewriteForView("MessageBox.Show(\"Saved\", \"Info\");", FormWith());

        Assert.Equal(["await MessageBoxFallback.ShowAsync(this, \"Saved\", \"Info\");"], result.MigratedStatements);
        Assert.True(result.RequiresAsync);
        Assert.Contains("MessageBoxFallback", result.RequiredFallbackKeys);
    }

    [Fact]
    public void RewriteForView_MessageBoxShowWithOnlyText_DefaultsTheCaption()
    {
        var result = Rewriter.RewriteForView("MessageBox.Show(\"Saved\");", FormWith());

        Assert.Equal(["await MessageBoxFallback.ShowAsync(this, \"Saved\", \"\");"], result.MigratedStatements);
    }

    /// <summary>
    /// The button/icon overloads return a DialogResult the caller normally inspects; translating
    /// only the call would silently change what the handler does.
    /// </summary>
    [Fact]
    public void RewriteForView_MessageBoxShowWithButtonsOverload_IsLeftAlone()
    {
        var result = Rewriter.RewriteForView(
            "MessageBox.Show(\"Sure?\", \"Confirm\", MessageBoxButtons.YesNo);", FormWith());

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Control flow --------------------------------------------------------------------

    [Fact]
    public void RewriteForView_IfWithATranslatableConditionAndBody_BecomesRealCode()
    {
        var form = FormWith(("statusLabel", "Label"), ("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView(
            """
            if (string.IsNullOrWhiteSpace(this.nameTextBox.Text))
            {
                this.statusLabel.Text = "Name is required";
            }
            """,
            form);

        Assert.Equal(
            [
                """
                if (string.IsNullOrWhiteSpace((nameTextBox.Text ?? string.Empty)))
                {
                    statusLabel.Text = "Name is required";
                }
                """,
            ],
            result.MigratedStatements);
        Assert.True(result.IsComplete);
    }

    [Fact]
    public void RewriteForView_IfElse_TranslatesBothBranches()
    {
        var form = FormWith(("statusLabel", "Label"), ("agreeCheckBox", "CheckBox"));

        var result = Rewriter.RewriteForView(
            """
            if (this.agreeCheckBox.Checked)
            {
                this.statusLabel.Text = "yes";
            }
            else
            {
                this.statusLabel.Text = "no";
            }
            """,
            form);

        Assert.Equal(
            [
                """
                if ((agreeCheckBox.IsChecked ?? false))
                {
                    statusLabel.Text = "yes";
                }
                else
                {
                    statusLabel.Text = "no";
                }
                """,
            ],
            result.MigratedStatements);
    }

    /// <summary>`else if` stays an `else if` rather than becoming a nested braced block.</summary>
    [Fact]
    public void RewriteForView_ElseIfChain_KeepsItsShape()
    {
        var form = FormWith(("statusLabel", "Label"), ("a", "CheckBox"), ("b", "CheckBox"));

        var result = Rewriter.RewriteForView(
            """
            if (this.a.Checked)
            {
                this.statusLabel.Text = "a";
            }
            else if (this.b.Checked)
            {
                this.statusLabel.Text = "b";
            }
            """,
            form);

        Assert.Contains("else if ((b.IsChecked ?? false))", Assert.Single(result.MigratedStatements));
    }

    /// <summary>Braces are added even where the original had none, so `else` cannot re-bind.</summary>
    [Fact]
    public void RewriteForView_BracelessIf_GetsBraces()
    {
        var form = FormWith(("statusLabel", "Label"), ("agreeCheckBox", "CheckBox"));

        var result = Rewriter.RewriteForView(
            "if (this.agreeCheckBox.Checked) this.statusLabel.Text = \"yes\";", form);

        Assert.Equal(
            [
                """
                if ((agreeCheckBox.IsChecked ?? false))
                {
                    statusLabel.Text = "yes";
                }
                """,
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// The prefix rule stops at the top level only. Inside a branch it is all-or-nothing: the
    /// un-migrated remainder is emitted *after* the whole statement, so a partly translated
    /// branch would silently drop its own tail with nothing at that spot to say so.
    /// </summary>
    [Fact]
    public void RewriteForView_IfWhoseBranchIsOnlyPartlyTranslatable_IsNotMigratedAtAll()
    {
        var form = FormWith(("statusLabel", "Label"), ("agreeCheckBox", "CheckBox"));

        var result = Rewriter.RewriteForView(
            """
            if (this.agreeCheckBox.Checked)
            {
                this.statusLabel.Text = "yes";
                PersistEverything();
            }
            """,
            form);

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_IfWithAnUntranslatableCondition_IsNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"), ("treeView1", "TreeView"));

        var result = Rewriter.RewriteForView(
            """
            if (this.treeView1.Nodes.Count > 0)
            {
                this.statusLabel.Text = "has nodes";
            }
            """,
            form);

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_EarlyReturnInsideAnIf_IsTranslated()
    {
        var form = FormWith(("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView(
            """
            if (string.IsNullOrEmpty(this.nameTextBox.Text))
            {
                return;
            }
            """,
            form);

        Assert.Contains("return;", Assert.Single(result.MigratedStatements));
    }

    /// <summary>Anything a branch needs propagates out to the whole handler.</summary>
    [Fact]
    public void RewriteForView_MessageBoxInsideAnIf_MakesTheWholeHandlerAsync()
    {
        var form = FormWith(("agreeCheckBox", "CheckBox"));

        var result = Rewriter.RewriteForView(
            """
            if (this.agreeCheckBox.Checked)
            {
                MessageBox.Show("Thanks");
            }
            """,
            form);

        Assert.True(result.RequiresAsync);
        Assert.Contains("MessageBoxFallback", result.RequiredFallbackKeys);
        Assert.Contains("await MessageBoxFallback.ShowAsync", Assert.Single(result.MigratedStatements));
    }

    // ---- Window navigation ---------------------------------------------------------------

    [Fact]
    public void RewriteForView_ShowDialogOnAnotherForm_OpensTheGeneratedViewModally()
    {
        var result = Rewriter.RewriteForView("new SettingsForm().ShowDialog();", FormWith(), Navigation());

        Assert.Equal(["await new SettingsView().ShowDialog(this);"], result.MigratedStatements);
        Assert.True(result.RequiresAsync);
        Assert.Contains("Demo.Views.Dialogs", result.RequiredUsings);
    }

    /// <summary>WinForms' ShowDialog(owner) - the translated call supplies the owner itself.</summary>
    [Fact]
    public void RewriteForView_ShowDialogWithAnExplicitOwner_IsStillTranslated()
    {
        var result = Rewriter.RewriteForView("new SettingsForm().ShowDialog(this);", FormWith(), Navigation());

        Assert.Equal(["await new SettingsView().ShowDialog(this);"], result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_ShowOnAnotherForm_OpensTheGeneratedViewModelessly()
    {
        var result = Rewriter.RewriteForView("new SettingsForm().Show();", FormWith(), Navigation());

        Assert.Equal(["new SettingsView().Show();"], result.MigratedStatements);
        Assert.False(result.RequiresAsync);
    }

    [Fact]
    public void RewriteForView_FormThatIsNotPartOfThisConversion_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView("new ThirdPartyForm().ShowDialog();", FormWith(), Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>The generated View constructor takes no arguments, so a Form built with any is left alone.</summary>
    [Fact]
    public void RewriteForView_FormConstructedWithArguments_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView("new SettingsForm(userId).ShowDialog();", FormWith(), Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// The shape most WinForms code actually uses. A converted dialog closes with a bool (see
    /// FormMigrationPlanner.PlanDialogResultButtons), so the whole comparison collapses into the
    /// awaited call.
    /// </summary>
    [Fact]
    public void RewriteForView_ShowDialogComparedToOk_BecomesTheAwaitedCall()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (new SettingsForm().ShowDialog(this) == DialogResult.OK)
            {
                this.statusLabel.Text = "accepted";
            }
            """,
            form,
            Navigation());

        Assert.Contains("if (await new SettingsView().ShowDialog<bool>(this))", Assert.Single(result.MigratedStatements));
        Assert.True(result.RequiresAsync);
        Assert.Contains("Demo.Views.Dialogs", result.RequiredUsings);
    }

    /// <summary>`== OK` and `!= Cancel` both mean "accepted"; the other two mean the opposite.</summary>
    [Theory]
    [InlineData("== DialogResult.OK", "await")]
    [InlineData("!= DialogResult.Cancel", "await")]
    [InlineData("== DialogResult.Cancel", "!await")]
    [InlineData("!= DialogResult.OK", "!await")]
    public void RewriteForView_DialogResultComparisons_AreNegatedCorrectly(string comparison, string expectedPrefix)
    {
        var result = Rewriter.RewriteForView(
            $"if (new SettingsForm().ShowDialog(this) {comparison}) {{ this.Close(); }}",
            FormWith(),
            Navigation());

        Assert.Contains($"if ({expectedPrefix} new SettingsView()", Assert.Single(result.MigratedStatements));
    }

    [Fact]
    public void RewriteForView_DialogResultComparisonOnALocal_IsTranslated()
    {
        var result = Rewriter.RewriteForView(
            """
            var dialog = new SettingsForm();
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                this.Close();
            }
            """,
            FormWith(),
            Navigation());

        Assert.Equal(2, result.MigratedStatements.Count);
        Assert.Contains("if (await dialog.ShowDialog<bool>(this))", result.MigratedStatements[1]);
    }

    /// <summary>
    /// A three-way dialog cannot be expressed as a bool, and inventing a wider result type would
    /// change what the converted dialog returns.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogResultComparedToYes_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            "if (new SettingsForm().ShowDialog(this) == DialogResult.Yes) { }", FormWith(), Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Component file dialogs ----------------------------------------------------------

    /// <summary>
    /// The one translation that changes an expression's shape: Avalonia has no dialog object to
    /// ask afterwards, so the picker's own return value becomes the selection - bound inline by a
    /// list pattern so nothing has to be inserted before the `if`.
    /// </summary>
    [Fact]
    public void RewriteForView_OpenFileDialogBranch_BecomesAnInlinedPicker()
    {
        var form = FormWith(("openFileDialog1", "OpenFileDialog"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (this.openFileDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.statusLabel.Text = this.openFileDialog1.FileName;
            }
            """,
            form);

        Assert.Equal(
            [
                """
                if (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions()) is [var openFileDialog1File, ..])
                {
                    statusLabel.Text = openFileDialog1File.Path.LocalPath;
                }
                """,
            ],
            result.MigratedStatements);
        Assert.True(result.RequiresAsync);
        Assert.Contains("Avalonia.Platform.Storage", result.RequiredUsings);
        Assert.Contains("openFileDialog1", result.InlinedDialogFields);
    }

    /// <summary>The save picker returns a single nullable file, so it needs a different pattern.</summary>
    [Fact]
    public void RewriteForView_SaveFileDialogBranch_UsesTheSingleFilePattern()
    {
        var form = FormWith(("saveFileDialog1", "SaveFileDialog"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (this.saveFileDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.statusLabel.Text = this.saveFileDialog1.FileName;
            }
            """,
            form);

        Assert.Contains(
            "if (await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions()) is { } saveFileDialog1File)",
            Assert.Single(result.MigratedStatements));
    }

    [Fact]
    public void RewriteForView_FolderBrowserBranch_TranslatesSelectedPath()
    {
        var form = FormWith(("folderBrowserDialog1", "FolderBrowserDialog"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (this.folderBrowserDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.statusLabel.Text = this.folderBrowserDialog1.SelectedPath;
            }
            """,
            form);

        var statement = Assert.Single(result.MigratedStatements);
        Assert.Contains("OpenFolderPickerAsync(new FolderPickerOpenOptions()) is [var folderBrowserDialog1Folder, ..]", statement);
        Assert.Contains("statusLabel.Text = folderBrowserDialog1Folder.Path.LocalPath;", statement);
    }

    /// <summary>The selection is a pattern variable scoped to the branch, not a lasting object.</summary>
    [Fact]
    public void RewriteForView_DialogPropertyReadAfterTheBranch_IsNotMigrated()
    {
        var form = FormWith(("openFileDialog1", "OpenFileDialog"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (this.openFileDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.statusLabel.Text = "picked";
            }
            this.statusLabel.Text = this.openFileDialog1.FileName;
            """,
            form);

        Assert.Single(result.MigratedStatements);
        Assert.Contains("openFileDialog1.FileName", result.RemainingBody);
    }

    /// <summary>An `else` runs when the user cancelled; it cannot see the selection.</summary>
    [Fact]
    public void RewriteForView_DialogBranchWithElse_TranslatesBothAndScopesTheSelection()
    {
        var form = FormWith(("openFileDialog1", "OpenFileDialog"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (this.openFileDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.statusLabel.Text = this.openFileDialog1.FileName;
            }
            else
            {
                this.statusLabel.Text = "cancelled";
            }
            """,
            form);

        var statement = Assert.Single(result.MigratedStatements);
        Assert.Contains("openFileDialog1File.Path.LocalPath", statement);
        Assert.Contains("statusLabel.Text = \"cancelled\";", statement);
    }

    /// <summary>
    /// The print dialogs have no Avalonia equivalent at all - Avalonia has no printing API, so
    /// unlike the colour and font dialogs there is nothing to wrap in a bundled window either.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogWithNoAvaloniaEquivalent_IsNotMigrated()
    {
        var form = FormWith(("printDialog1", "PrintDialog"), ("panel1", "Panel"));

        var result = Rewriter.RewriteForView(
            "if (this.printDialog1.ShowDialog(this) == DialogResult.OK) { this.panel1.Visible = true; }",
            form,
            Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>Multi-select has no single path to bind, so the whole branch is left alone.</summary>
    [Fact]
    public void RewriteForView_DialogFileNamesCollection_IsNotMigrated()
    {
        var form = FormWith(("openFileDialog1", "OpenFileDialog"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (this.openFileDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.statusLabel.Text = this.openFileDialog1.FileNames[0];
            }
            """,
            form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A failed statement must not leave the method marked async: the requirements an expression
    /// records are rolled back with it.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogComparisonInsideAnUntranslatableStatement_LeavesNoAsyncBehind()
    {
        var result = Rewriter.RewriteForView(
            "var accepted = new SettingsForm().ShowDialog(this) == DialogResult.Yes;",
            FormWith(),
            Navigation());

        Assert.Empty(result.MigratedStatements);
        Assert.False(result.RequiresAsync);
    }

    /// <summary>A converted UserControl is not a Window, so it cannot own a modal dialog.</summary>
    [Fact]
    public void RewriteForView_ShowDialogFromAUserControlView_IsNotMigratedButShowStillIs()
    {
        var inUserControl = Navigation(hostIsWindow: false);

        Assert.Empty(Rewriter.RewriteForView("new SettingsForm().ShowDialog();", FormWith(), inUserControl).MigratedStatements);
        Assert.Equal(
            ["new SettingsView().Show();"],
            Rewriter.RewriteForView("new SettingsForm().Show();", FormWith(), inUserControl).MigratedStatements);
    }

    [Fact]
    public void RewriteForViewModel_FormNavigation_IsNeverMigrated()
    {
        var result = Rewriter.RewriteForViewModel("new SettingsForm().Show();", FormWith(), []);

        Assert.Empty(result.MigratedStatements);
    }

    private static ViewNavigationContext Navigation(bool hostIsWindow = true) =>
        new(
            new Dictionary<string, FormViewInfo>(StringComparer.Ordinal)
            {
                ["SettingsForm"] = new("SettingsForm", "SettingsView", "Demo.Views.Dialogs"),
            },
            hostIsWindow);

    // ---- What must NOT be migrated -------------------------------------------------------

    [Fact]
    public void RewriteForView_PropertyOutsideTheBindableCatalog_IsNotMigrated()
    {
        var form = FormWith(("treeView1", "TreeView"));

        var result = Rewriter.RewriteForView("this.treeView1.BeginUpdate();", form);

        Assert.Empty(result.MigratedStatements);
        Assert.Equal("this.treeView1.BeginUpdate();", result.RemainingBody);
    }

    /// <summary>
    /// A fallback control only exposes what its bundled template demonstrably has -
    /// StatusStripFallback is a StackPanel, which has no Text of any kind.
    /// </summary>
    [Fact]
    public void RewriteForView_PropertyOnAFallbackThatDoesNotExposeIt_IsNotMigrated()
    {
        var form = FormWith(("statusStrip1", "StatusStrip"));

        var result = Rewriter.RewriteForView("this.statusStrip1.Text = \"Ready\";", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// ...but every bundled template except the ErrorProvider one derives from Avalonia's
    /// Control, so the universal members are a known fact on all of them. Refusing
    /// `statusStrip1.Visible = false;` - which this did until the table said so - was a gap in
    /// the table, not a limit of the template.
    /// </summary>
    [Fact]
    public void RewriteForView_UniversalMemberOnAFallback_IsMigrated()
    {
        var form = FormWith(("statusStrip1", "StatusStrip"), ("propertyGrid1", "PropertyGrid"));

        var result = Rewriter.RewriteForView(
            """
            this.statusStrip1.Visible = false;
            this.propertyGrid1.Focus();
            """,
            form);

        Assert.Equal(
            ["statusStrip1.IsVisible = false;", "propertyGrid1.Focus();"],
            result.MigratedStatements);
    }

    /// <summary>
    /// RichTextBoxFallback derives from Avalonia's TextBox, so its Text is a known fact rather
    /// than a guess - and these templates ship in this repo, which is what makes that checkable.
    /// </summary>
    [Fact]
    public void RewriteForView_PropertyOnAFallbackThatExposesIt_IsMigrated()
    {
        var form = FormWith(("notesRichTextBox", "RichTextBox"), ("maskedTextBox1", "MaskedTextBox"));

        var result = Rewriter.RewriteForView(
            """
            this.notesRichTextBox.Text = "hello";
            this.maskedTextBox1.Text = this.notesRichTextBox.Text;
            """,
            form);

        Assert.Equal(
            [
                "notesRichTextBox.Text = \"hello\";",
                "maskedTextBox1.Text = (notesRichTextBox.Text ?? string.Empty);",
            ],
            result.MigratedStatements);
    }

    /// <summary>The ToolStrip items are Direct-mapped, so their values were always reachable in principle.</summary>
    [Theory]
    [InlineData("ToolStripStatusLabel", "Text = \"busy\"", "field1.Text = \"busy\";")]
    [InlineData("ToolStripButton", "Text = \"Go\"", "field1.Content = \"Go\";")]
    [InlineData("ToolStripMenuItem", "Text = \"File\"", "field1.Header = \"File\";")]
    [InlineData("ToolStripMenuItem", "Checked = true", "field1.IsChecked = true;")]
    [InlineData("ToolStripProgressBar", "Value = 40", "field1.Value = 40;")]
    public void RewriteForView_ToolStripItemProperties_AreTranslated(string typeName, string assignment, string expected)
    {
        var form = FormWith(("field1", typeName));

        var result = Rewriter.RewriteForView($"this.field1.{assignment};", form);

        Assert.Equal([expected], result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_CallToAHelperMethod_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView("SetBusy(true);", FormWith());

        Assert.Empty(result.MigratedStatements);
    }

    // ---- EventArgs -----------------------------------------------------------------------

    /// <summary>Avalonia spells these exactly as WinForms did, so the member passes through.</summary>
    [Theory]
    [InlineData("ScrollEventArgs", "NewValue")]
    [InlineData("RangeBaseValueChangedEventArgs", "NewValue")]
    public void RewriteForView_EventArgsMemberAvaloniaSpellsTheSame_PassesThrough(string argsType, string member)
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            $"this.statusLabel.Text = e.{member}.ToString();",
            form,
            navigation: null,
            new HandlerSignature("e", argsType, ["trackBar1"]));

        Assert.Equal([$"statusLabel.Text = e.{member}.ToString();"], result.MigratedStatements);
    }

    /// <summary>
    /// WinForms' e.X/e.Y are relative to the control that raised the event - which is exactly
    /// what Avalonia's GetPosition takes.
    /// </summary>
    [Fact]
    public void RewriteForView_PointerCoordinates_BecomeGetPositionOnTheRaisingControl()
    {
        var form = FormWith(("statusLabel", "Label"), ("canvas", "Panel"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = $\"{e.X},{e.Y}\";",
            form,
            navigation: null,
            new HandlerSignature("e", "PointerPressedEventArgs", ["canvas"]));

        Assert.Equal(
            ["statusLabel.Text = $\"{e.GetPosition(canvas).X},{e.GetPosition(canvas).Y}\";"],
            result.MigratedStatements);
    }

    /// <summary>A shared handler has no single raising control, so there is no exact answer.</summary>
    [Fact]
    public void RewriteForView_PointerCoordinatesOnASharedHandler_AreNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = e.X.ToString();",
            form,
            navigation: null,
            new HandlerSignature("e", "PointerPressedEventArgs", SourceControlFieldNames: []));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>An args type that is plain .NET reached the generated project untouched.</summary>
    [Fact]
    public void RewriteForView_MemberOfAnUnchangedArgsType_PassesThrough()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = e.FullPath;",
            form,
            navigation: null,
            new HandlerSignature("e", "FileSystemEventArgs", ["watcher1"]));

        Assert.Equal(["statusLabel.Text = e.FullPath;"], result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_AssignmentToAnEventArgsMember_IsTranslated()
    {
        var result = Rewriter.RewriteForView(
            "e.Cancel = true;",
            FormWith(),
            navigation: null,
            new HandlerSignature("e", "WindowClosingEventArgs", SourceControlFieldNames: []));

        Assert.Equal(["e.Cancel = true;"], result.MigratedStatements);
    }

    /// <summary>A computed translation is a read; there is nothing to assign to.</summary>
    [Fact]
    public void RewriteForView_AssignmentToAComputedEventArgsMember_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            "e.X = 5;",
            FormWith(("canvas", "Panel")),
            navigation: null,
            new HandlerSignature("e", "PointerPressedEventArgs", ["canvas"]));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// An args member with no counterpart at all is still left for a human - the grid cell pair
    /// stopped being an example of that once the row and column objects were read properly.
    /// </summary>
    [Fact]
    public void RewriteForView_EventArgsMemberWithNoExactEquivalent_IsNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"), ("grid1", "DataGridView"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = e.Handled.ToString();",
            form,
            navigation: null,
            new HandlerSignature("e", "DataGridCellPointerPressedEventArgs", ["grid1"]));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// Plain <c>EventArgs</c> is the fallback the planner uses when an event has no Avalonia
    /// equivalent, so it means "unknown type" - while the original body is reaching for members
    /// of the richer WinForms args type it was written against. Treating it as pass-through
    /// emitted `e.ProgressPercentage` on a parameter declared `EventArgs`, which does not compile.
    /// </summary>
    [Fact]
    public void RewriteForView_MemberOnPlainEventArgs_IsNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = e.ProgressPercentage.ToString();",
            form,
            navigation: null,
            new HandlerSignature("e", "EventArgs", ["worker1"]));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>Without signature information nothing about `e` can be resolved.</summary>
    [Fact]
    public void RewriteForView_WithoutAHandlerSignature_EventArgsMembersAreNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView("this.statusLabel.Text = e.FullPath;", form);

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Loops ---------------------------------------------------------------------------

    /// <summary>
    /// The loop variable is a plain value for the same reason any other local is: the collection
    /// expression had to translate, so it is a BCL value and so are its elements.
    /// </summary>
    [Fact]
    public void RewriteForView_ForEach_TranslatesCollectionAndBody()
    {
        var form = FormWith(("nameTextBox", "TextBox"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            foreach (var letter in this.nameTextBox.Text)
            {
                this.statusLabel.Text = letter.ToString();
            }
            """,
            form);

        Assert.Equal(
            [
                """
                foreach (var letter in (nameTextBox.Text ?? string.Empty))
                {
                    statusLabel.Text = letter.ToString();
                }
                """,
            ],
            result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_ForLoop_TranslatesHeaderAndBody()
    {
        var form = FormWith(("progressBar1", "ProgressBar"));

        var result = Rewriter.RewriteForView(
            """
            for (var i = 0; i <= 100; i += 10)
            {
                this.progressBar1.Value = i;
            }
            """,
            form);

        Assert.Equal(
            [
                """
                for (var i = 0; i <= 100; i += 10)
                {
                    progressBar1.Value = i;
                }
                """,
            ],
            result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_ForLoopWithPostfixIncrement_IsTranslated()
    {
        var form = FormWith(("progressBar1", "ProgressBar"));

        var result = Rewriter.RewriteForView(
            """
            for (int i = 0; i < 10; i++)
            {
                this.progressBar1.Value = i;
            }
            """,
            form);

        Assert.Contains("for (int i = 0; i < 10; i++)", Assert.Single(result.MigratedStatements));
    }

    [Fact]
    public void RewriteForView_While_TranslatesConditionAndBody()
    {
        var form = FormWith(("progressBar1", "ProgressBar"));

        var result = Rewriter.RewriteForView(
            """
            var i = 0;
            while (i < 10)
            {
                this.progressBar1.Value = i;
                i++;
            }
            """,
            form);

        Assert.Equal(2, result.MigratedStatements.Count);
        Assert.Contains("while (i < 10)", result.MigratedStatements[1]);
        Assert.Contains("i++;", result.MigratedStatements[1]);
    }

    /// <summary>All-or-nothing inside the body, exactly as in an `if` branch.</summary>
    [Fact]
    public void RewriteForView_LoopWhoseBodyIsOnlyPartlyTranslatable_IsNotMigratedAtAll()
    {
        var form = FormWith(("nameTextBox", "TextBox"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            foreach (var letter in this.nameTextBox.Text)
            {
                this.statusLabel.Text = letter.ToString();
                PersistEverything();
            }
            """,
            form);

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_LoopVariable_DoesNotLeakPastTheLoop()
    {
        var form = FormWith(("nameTextBox", "TextBox"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            foreach (var letter in this.nameTextBox.Text)
            {
                this.statusLabel.Text = letter.ToString();
            }
            this.statusLabel.Text = letter.ToString();
            """,
            form);

        Assert.Single(result.MigratedStatements);
        Assert.Contains("letter.ToString()", result.RemainingBody);
    }

    [Fact]
    public void RewriteForView_ForEachOverAnUntranslatableCollection_IsNotMigrated()
    {
        var form = FormWith(("treeView1", "TreeView"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            foreach (var node in this.treeView1.Nodes)
            {
                this.statusLabel.Text = "x";
            }
            """,
            form);

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Local variables -----------------------------------------------------------------

    [Fact]
    public void RewriteForView_LocalDeclarationAndUse_AreBothTranslated()
    {
        var form = FormWith(("nameTextBox", "TextBox"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            var name = this.nameTextBox.Text;
            this.statusLabel.Text = name;
            """,
            form);

        Assert.Equal(
            ["var name = (nameTextBox.Text ?? string.Empty);", "statusLabel.Text = name;"],
            result.MigratedStatements);
        Assert.True(result.IsComplete);
    }

    /// <summary>
    /// A translatable initializer can only produce a plain .NET value, so members of the local
    /// are plain .NET too - the same argument that allows members of a control property.
    /// </summary>
    [Fact]
    public void RewriteForView_MemberOfALocal_IsTranslated()
    {
        var form = FormWith(("nameTextBox", "TextBox"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            var name = this.nameTextBox.Text;
            this.statusLabel.Text = name.Trim().ToUpper();
            """,
            form);

        Assert.Equal("statusLabel.Text = name.Trim().ToUpper();", result.MigratedStatements[1]);
    }

    [Fact]
    public void RewriteForView_ExplicitKeywordType_IsKept()
    {
        var form = FormWith(("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView("string name = this.nameTextBox.Text;", form);

        Assert.Equal(["string name = (nameTextBox.Text ?? string.Empty);"], result.MigratedStatements);
    }

    /// <summary>A named type could be a WinForms type whose translation is a different type entirely.</summary>
    [Fact]
    public void RewriteForView_ExplicitNamedType_IsNotMigrated()
    {
        var form = FormWith(("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView("StringBuilder name = this.nameTextBox.Text;", form);

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_LocalWithAnUntranslatableInitializer_IsNotMigrated()
    {
        var form = FormWith(("treeView1", "TreeView"));

        var result = Rewriter.RewriteForView("var count = this.treeView1.Nodes.Count;", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// The statements that would have used it are exactly the ones that did not translate, so a
    /// local stranded at the end of a partial prefix is dead - and a constant one would be CS0219.
    /// </summary>
    [Fact]
    public void RewriteForView_LocalStrandedAtTheEndOfAPartialPrefix_IsDropped()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            this.statusLabel.Text = "Working";
            var attempts = 0;
            PersistEverything();
            """,
            form);

        Assert.Equal(["statusLabel.Text = \"Working\";"], result.MigratedStatements);
        Assert.Contains("var attempts = 0;", result.RemainingBody);
    }

    [Fact]
    public void RewriteForView_LocalDeclaredInsideABranch_DoesNotLeakPastIt()
    {
        var form = FormWith(("agreeCheckBox", "CheckBox"), ("statusLabel", "Label"), ("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView(
            """
            if (this.agreeCheckBox.Checked)
            {
                var name = this.nameTextBox.Text;
                this.statusLabel.Text = name;
            }
            this.statusLabel.Text = name;
            """,
            form);

        // The `if` translates; the trailing use of the now-out-of-scope local does not.
        Assert.Single(result.MigratedStatements);
        Assert.Contains("this.statusLabel.Text = name;", result.RemainingBody);
    }

    [Fact]
    public void RewriteForView_ConstLocal_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView("const int limit = 5;", FormWith());

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_LocalHoldingAConvertedForm_OpensItThroughTheView()
    {
        var result = Rewriter.RewriteForView(
            """
            var dialog = new SettingsForm();
            dialog.ShowDialog(this);
            """,
            FormWith(),
            Navigation());

        Assert.Equal(
            ["var dialog = new SettingsView();", "await dialog.ShowDialog(this);"],
            result.MigratedStatements);
        Assert.True(result.RequiresAsync);
        Assert.Contains("Demo.Views.Dialogs", result.RequiredUsings);
    }

    /// <summary>An Avalonia Window is not IDisposable, so there is no disposal to preserve.</summary>
    [Fact]
    public void RewriteForView_UsingVarHoldingAConvertedForm_DropsTheUsing()
    {
        var result = Rewriter.RewriteForView(
            """
            using var dialog = new SettingsForm();
            dialog.ShowDialog(this);
            """,
            FormWith(),
            Navigation());

        Assert.Equal("var dialog = new SettingsView();", result.MigratedStatements[0]);
    }

    /// <summary>On anything else a `using` would be discarding a real Dispose call.</summary>
    [Fact]
    public void RewriteForView_UsingVarOnANonFormInitializer_IsNotMigrated()
    {
        var form = FormWith(("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView("using var name = this.nameTextBox.Text;", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A View is something you open, not a value to read members off - so the read stops the
    /// prefix, and the declaration above it is then stranded and dropped with it.
    /// </summary>
    [Fact]
    /// <summary>
    /// A dialog's *own* public property is not something the conversion can name: the generated
    /// View carries the controls and the handlers, not the Form's public surface, so
    /// <c>dialog.EnteredText</c> would compile against a member that does not exist.
    /// </summary>
    public void RewriteForView_FormViewLocalUsedAsAValue_StopsThePrefixAtTheDeclaration()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            this.statusLabel.Text = "before";
            var dialog = new SettingsForm();
            this.statusLabel.Text = dialog.EnteredText;
            """,
            form,
            Navigation());

        Assert.Equal(["statusLabel.Text = \"before\";"], result.MigratedStatements);
        Assert.Contains("var dialog = new SettingsForm();", result.RemainingBody);
        Assert.Contains("dialog.EnteredText", result.RemainingBody);
    }

    [Fact]
    public void RewriteForView_UnknownStaticReceiver_IsNotMigrated()
    {
        var form = FormWith(("label1", "Label"));

        var result = Rewriter.RewriteForView("label1.Text = Screen.PrimaryScreen.DeviceName;", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// Clipboard.GetText is awaited in place - C# allows that anywhere in an async method, in the
    /// same evaluation order - and WinForms' "" for an empty clipboard is Avalonia's null.
    /// </summary>
    [Fact]
    public void RewriteForView_ClipboardGetText_IsAwaitedWhereItWasCalled()
    {
        var result = Rewriter.RewriteForView("label1.Text = \"Got \" + Clipboard.GetText();", FormWith(("label1", "Label")));

        Assert.Equal(
            ["label1.Text = \"Got \" + (await TopLevel.GetTopLevel(this)!.Clipboard!.TryGetTextAsync() ?? string.Empty);"],
            result.MigratedStatements);
        Assert.True(result.RequiresAsync);
    }

    [Fact]
    public void RewriteForView_UnparseableBody_IsLeftEntirelyAlone()
    {
        var result = Rewriter.RewriteForView("this.label1.Text = ;;;", FormWith(("label1", "Label")));

        Assert.Empty(result.MigratedStatements);
        Assert.Equal("this.label1.Text = ;;;", result.RemainingBody);
    }

    // ---- The prefix rule -----------------------------------------------------------------

    /// <summary>
    /// Migrating statements 1 and 3 while dropping 2 would produce a method that looks migrated
    /// but silently skips work, so migration stops at the first statement it cannot translate.
    /// </summary>
    [Fact]
    public void RewriteForView_UnmigratableStatementInTheMiddle_StopsThereAndKeepsTheRestVerbatim()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            this.statusLabel.Text = "Working";
            DoTheWork();
            this.statusLabel.Text = "Done";
            """,
            form);

        Assert.Equal(["statusLabel.Text = \"Working\";"], result.MigratedStatements);
        Assert.False(result.IsComplete);
        Assert.Equal(
            """
            DoTheWork();
            this.statusLabel.Text = "Done";
            """,
            result.RemainingBody);
        Assert.Equal(3, result.TotalStatementCount);
    }

    [Fact]
    public void RewriteForView_EmptyBody_MigratesNothing()
    {
        var result = Rewriter.RewriteForView("", FormWith());

        Assert.Empty(result.MigratedStatements);
        Assert.False(result.IsComplete);
    }

    // ---- ViewModel target: no controls, only [ObservableProperty] ------------------------

    [Fact]
    public void RewriteForViewModel_ControlPropertyAccess_BecomesTheBoundViewModelProperty()
    {
        var form = FormWith(("counterLabel", "Label"));
        var bound = new[] { new BoundPropertyPlan("counterLabel", "Text", "CounterLabelText", "string", "") };

        var result = Rewriter.RewriteForViewModel(
            "this.counterLabel.Text = (int.Parse(this.counterLabel.Text) + 1).ToString();", form, bound);

        Assert.Equal(["CounterLabelText = (int.Parse(CounterLabelText) + 1).ToString();"], result.MigratedStatements);
        Assert.True(result.IsComplete);
    }

    /// <summary>A ViewModel has no Window to close and no owner for a dialog.</summary>
    [Theory]
    [InlineData("this.Close();")]
    [InlineData("MessageBox.Show(\"hi\");")]
    public void RewriteForViewModel_WindowAndDialogApis_AreNotMigrated(string body)
    {
        var result = Rewriter.RewriteForViewModel(body, FormWith(), []);

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForViewModel_PropertyWithNoBoundPlan_IsNotMigrated()
    {
        var form = FormWith(("label1", "Label"));

        var result = Rewriter.RewriteForViewModel("label1.Text = \"x\";", form, []);

        Assert.Empty(result.MigratedStatements);
    }

    // ---- The dialog-result contract, hand-written side -----------------------------------

    /// <summary>
    /// `DialogResult = ...; Close();` is *one* act, and has to be translated as one: taken a
    /// statement at a time, the trailing bare `Close()` would close the window with
    /// `default(bool)` and overwrite the result the line above just set.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogResultThenClose_CollapsesIntoASingleCloseWithTheResult()
    {
        var form = FormWith(("okButton", "Button"));

        var result = Rewriter.RewriteForView(
            """
            DialogResult = DialogResult.OK;
            Close();
            """,
            form,
            Navigation());

        Assert.Equal(["Close(true);"], result.MigratedStatements);
        Assert.True(result.IsComplete);
    }

    /// <summary>
    /// Under --with-web the main View is a UserControl that only <em>reaches</em> its Window, and
    /// a UserControl has no Close - the tail has to go through the Window like every other close.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogResultTailInAViewThatOnlyReachesItsWindow_ClosesThroughIt()
    {
        var navigation = new ViewNavigationContext(
            new Dictionary<string, FormViewInfo>(StringComparer.Ordinal), HostIsWindow: false, WindowExpression: "ViewWindow.Of(this)");

        var result = Rewriter.RewriteForView(
            """
            DialogResult = DialogResult.OK;
            Close();
            """,
            FormWith(("okButton", "Button")),
            navigation);

        Assert.Equal(["ViewWindow.Of(this).Close(true);"], result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_DialogResultAlone_StillCloses()
    {
        var result = Rewriter.RewriteForView("this.DialogResult = DialogResult.Cancel;", FormWith(), Navigation());

        Assert.Equal(["Close(false);"], result.MigratedStatements);
        Assert.True(result.IsComplete);
    }

    [Fact]
    public void RewriteForView_StatementsBeforeTheDialogResult_AreKeptInOrder()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            this.statusLabel.Text = "Saving";
            DialogResult = DialogResult.Yes;
            Close();
            """,
            form,
            Navigation());

        Assert.Equal(["statusLabel.Text = \"Saving\";", "Close(true);"], result.MigratedStatements);
    }

    /// <summary>
    /// In WinForms the handler keeps running after the assignment; in Avalonia the Close is the
    /// end. Where the original still had work to do, the two are not the same thing.
    /// </summary>
    [Fact]
    public void RewriteForView_WorkAfterTheDialogResult_IsNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            DialogResult = DialogResult.OK;
            this.statusLabel.Text = "after";
            """,
            form,
            Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A three-way dialog cannot round-trip through a bool, and widening the result type would
    /// change what every converted dialog returns.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogResultWithNoBoolAnswer_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView("DialogResult = DialogResult.Retry;", FormWith(), Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_DialogResultInAUserControl_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            "DialogResult = DialogResult.OK;", FormWith(), Navigation(hostIsWindow: false));

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Window properties ---------------------------------------------------------------

    [Fact]
    public void RewriteForView_FormTextAndWindowState_BecomeTheirWindowCounterparts()
    {
        var result = Rewriter.RewriteForView(
            """
            this.Text = "Report";
            WindowState = FormWindowState.Maximized;
            this.TopMost = true;
            """,
            FormWith(),
            Navigation());

        Assert.Equal(
            [
                "Title = \"Report\";",
                "WindowState = WindowState.Maximized;",
                "Topmost = true;",
            ],
            result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_ReadingTheFormTitle_IsNullGuardedLikeAnyOtherStringRead()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView("this.statusLabel.Text = this.Text;", form, Navigation());

        Assert.Equal(["statusLabel.Text = (Title ?? string.Empty);"], result.MigratedStatements);
    }

    /// <summary>A converted UserControl has no Title, so the same statement must not translate.</summary>
    [Fact]
    public void RewriteForView_WindowPropertyInAUserControl_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            "this.Text = \"Report\";", FormWith(), Navigation(hostIsWindow: false));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>The window property a *dialog* carries, reached through the local that holds it.</summary>
    [Fact]
    public void RewriteForView_WindowPropertyOnAFormViewLocal_IsTranslated()
    {
        var result = Rewriter.RewriteForView(
            """
            var dialog = new SettingsForm();
            dialog.Text = "About";
            dialog.ShowDialog(this);
            """,
            FormWith(),
            Navigation());

        Assert.Equal(
            [
                "var dialog = new SettingsView();",
                "dialog.Title = \"About\";",
                "await dialog.ShowDialog(this);",
            ],
            result.MigratedStatements);
        Assert.True(result.RequiresAsync);
    }

    /// <summary>A local of the same name shadows the form's own property, exactly as in C#.</summary>
    [Fact]
    public void RewriteForView_LocalNamedLikeAWindowProperty_ShadowsIt()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            var Text = "local";
            this.statusLabel.Text = Text;
            """,
            form,
            Navigation());

        Assert.Equal(
            ["var Text = \"local\";", "statusLabel.Text = Text;"],
            result.MigratedStatements);
    }

    /// <summary>
    /// The size properties are deliberately absent: WinForms measures the outer frame and
    /// Avalonia does not, so there is no fixed conversion between them.
    /// </summary>
    [Fact]
    public void RewriteForView_FormSize_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView("this.Width = 400;", FormWith(), Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    // ---- The DispatcherTimer this conversion creates itself -------------------------------

    [Fact]
    public void RewriteForView_TimerMembers_AreTranslatedAgainstTheGeneratedDispatcherTimer()
    {
        var form = FormWith(("clockTimer", "Timer"));
        var timers = new HashSet<string>(StringComparer.Ordinal) { "clockTimer" };

        var result = Rewriter.RewriteForView(
            """
            this.clockTimer.Enabled = !this.clockTimer.Enabled;
            this.clockTimer.Interval = 250;
            this.clockTimer.Stop();
            """,
            form,
            Navigation(),
            dispatcherTimerFields: timers);

        Assert.Equal(
            [
                "clockTimer.IsEnabled = !clockTimer.IsEnabled;",
                "clockTimer.Interval = TimeSpan.FromMilliseconds(250);",
                "clockTimer.Stop();",
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// WinForms counts Interval in int milliseconds, Avalonia holds a TimeSpan. A write can be
    /// wrapped faithfully; a read would compile and quietly mean something else.
    /// </summary>
    [Fact]
    public void RewriteForView_ReadingTimerInterval_IsNotMigrated()
    {
        var form = FormWith(("clockTimer", "Timer"), ("statusLabel", "Label"));
        var timers = new HashSet<string>(StringComparer.Ordinal) { "clockTimer" };

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = this.clockTimer.Interval.ToString();",
            form,
            Navigation(),
            dispatcherTimerFields: timers);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>A Timer with no Tick handler never becomes a field, so nothing may name it.</summary>
    [Fact]
    public void RewriteForView_TimerThatWasNeverPlanned_IsNotMigrated()
    {
        var form = FormWith(("clockTimer", "Timer"));

        var result = Rewriter.RewriteForView("this.clockTimer.Stop();", form, Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    // ---- sender, the clipboard, and drag payloads -----------------------------------------

    /// <summary>
    /// In a handler wired to exactly one control, `sender` provably *is* that control - so the
    /// local becomes another name for its field and the cast disappears rather than being
    /// translated. Casting to the Avalonia element type would need the semantic model this
    /// converter deliberately does without.
    /// </summary>
    [Fact]
    public void RewriteForView_SenderCastOnASingleControlHandler_BecomesAnAliasForThatControl()
    {
        var form = FormWith(("okButton", "Button"));

        var result = Rewriter.RewriteForView(
            """
            var button = (Button)sender!;
            button.Text = "Clicked";
            button.Enabled = false;
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "RoutedEventArgs", ["okButton"]));

        Assert.Equal(
            ["okButton.Content = \"Clicked\";", "okButton.IsEnabled = false;"],
            result.MigratedStatements);
        Assert.True(result.IsComplete);
    }

    /// <summary>
    /// One handler on N buttons - how WinForms shares a handler at all. There is no single field
    /// to alias, so the cast survives against the *Avalonia* element type, and the local stands
    /// for a control of that type: everything the body says about it is checked against the one
    /// type all the wired controls share.
    /// </summary>
    [Fact]
    public void RewriteForView_SenderCastOnAHandlerSharedBySameTypedControls_CastsToTheAvaloniaElement()
    {
        var form = FormWith(("okButton", "Button"), ("cancelButton", "Button"));

        var result = Rewriter.RewriteForView(
            """
            var button = (Button)sender!;
            button.Text = "Clicked";
            button.Enabled = false;
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "RoutedEventArgs", ["okButton", "cancelButton"]));

        Assert.Equal(
            [
                "var button = (Button)sender!;",
                "button.Content = \"Clicked\";",
                "button.IsEnabled = false;",
            ],
            result.MigratedStatements);
        Assert.True(result.IsComplete);
    }

    /// <summary>
    /// Mixed types stay refused - telling them apart is the whole reason such a handler reads
    /// `sender`, and no single cast is valid for both.
    /// </summary>
    [Fact]
    public void RewriteForView_SenderCastOnAHandlerSharedByDifferentTypes_IsNotMigrated()
    {
        var form = FormWith(("okButton", "Button"), ("agreeCheckBox", "CheckBox"));

        var result = Rewriter.RewriteForView(
            """
            var button = (Button)sender!;
            button.Text = "Clicked";
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "RoutedEventArgs", ["okButton", "agreeCheckBox"]));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>A Form-level event has no raising control at all, so there is nothing to cast to.</summary>
    [Fact]
    public void RewriteForView_SenderCastOnAFormLevelHandler_IsNotMigrated()
    {
        var form = FormWith(("okButton", "Button"));

        var result = Rewriter.RewriteForView(
            """
            var button = (Button)sender!;
            button.Text = "Clicked";
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "RoutedEventArgs", SourceControlFieldNames: []));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A base-type cast is refused rather than widened: what the body does with the local is
    /// checked against the actual control either way, so accepting it would only let the
    /// translated code claim something the original did not.
    /// </summary>
    [Fact]
    public void RewriteForView_SenderCastToADifferentType_IsNotMigrated()
    {
        var form = FormWith(("okButton", "Button"));

        var result = Rewriter.RewriteForView(
            """
            var control = (Control)sender!;
            control.Text = "Clicked";
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "RoutedEventArgs", ["okButton"]));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// `sender is Label label` - the shared handler's other way of naming the control that raised
    /// it. Every wired control is a Label, so the test is always true, on the Avalonia sender just
    /// as on the WinForms one: it stays, against the element type, and the pattern variable is a
    /// control for the rest of the body.
    /// </summary>
    [Fact]
    public void RewriteForView_SenderTypePattern_TestsTheAvaloniaElement_AndNamesTheControl()
    {
        var form = FormWith(("card1", "Label"), ("card2", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (sender is Label label)
            {
                label.Text = "open";
            }
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "PointerPressedEventArgs", ["card1", "card2"]));

        Assert.Equal(
            ["if (sender is TextBlock label)\n{\n    label.Text = \"open\";\n}"],
            result.MigratedStatements);
        Assert.True(result.IsComplete);
    }

    /// <summary>The guard-clause spelling: the variable is in scope after the `if`, as in C#.</summary>
    [Fact]
    public void RewriteForView_NegatedSenderTypePattern_GuardsTheRestOfTheBody()
    {
        var form = FormWith(("okButton", "Button"), ("cancelButton", "Button"));

        var result = Rewriter.RewriteForView(
            """
            if (sender is not Button button)
                return;
            button.Enabled = false;
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "RoutedEventArgs", ["okButton", "cancelButton"]));

        Assert.Equal(
            ["if (sender is not Button button)\n{\n    return;\n}", "button.IsEnabled = false;"],
            result.MigratedStatements);
        Assert.True(result.IsComplete);
    }

    /// <summary>A type test that could be false - the handler is also on a CheckBox - is what the handler is *for*: refused.</summary>
    [Fact]
    public void RewriteForView_SenderTypePatternOverMixedTypes_IsNotMigrated()
    {
        var form = FormWith(("okButton", "Button"), ("agreeCheckBox", "CheckBox"));

        var result = Rewriter.RewriteForView(
            """
            if (sender is Button button)
            {
                button.Text = "x";
            }
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "RoutedEventArgs", ["okButton", "agreeCheckBox"]));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>`as` says what the cast says wherever the cast is admissible - it never yields null there.</summary>
    [Fact]
    public void RewriteForView_SenderAsCast_IsTheSameAliasAsTheCast()
    {
        var form = FormWith(("okButton", "Button"));

        var result = Rewriter.RewriteForView(
            """
            var button = sender as Button;
            button.Text = "Clicked";
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "RoutedEventArgs", ["okButton"]));

        Assert.Equal(["okButton.Content = \"Clicked\";"], result.MigratedStatements);
    }

    /// <summary>
    /// The cast used in place, on a single-control handler, is that control's field. A cast to a
    /// type the control is not stays refused.
    /// </summary>
    [Theory]
    [InlineData("((Button)sender).Text = \"Clicked\";", true)]
    [InlineData("(sender as Button).Enabled = false;", true)]
    [InlineData("((Label)sender).Text = \"Clicked\";", false)]
    public void RewriteForView_InlineSenderCast_OnASingleControlHandler_IsItsField(string body, bool migrates)
    {
        var form = FormWith(("okButton", "Button"));

        var result = Rewriter.RewriteForView(
            body, form, Navigation(), new HandlerSignature("e", "RoutedEventArgs", ["okButton"]));

        Assert.Equal(migrates, result.MigratedStatements.Count == 1);
        if (migrates)
        {
            Assert.StartsWith("okButton.", result.MigratedStatements[0]);
        }
    }

    [Fact]
    public void RewriteForView_ClipboardSetText_GoesThroughTheTopLevelAndTurnsTheHandlerAsync()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView("Clipboard.SetText(this.statusLabel.Text);", form);

        Assert.Equal(
            ["await TopLevel.GetTopLevel(this)!.Clipboard!.SetTextAsync((statusLabel.Text ?? string.Empty));"],
            result.MigratedStatements);
        Assert.True(result.RequiresAsync);
    }

    [Fact]
    public void RewriteForView_DragEffectAndPayloadQuery_AreTranslated()
    {
        var form = FormWith(("dropPanel", "Panel"));

        var result = Rewriter.RewriteForView(
            """
            e.Effect = e.Data!.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "DragEventArgs", ["dropPanel"]));

        Assert.Equal(
            ["e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;"],
            result.MigratedStatements);
    }

    /// <summary>
    /// Reading the payload is a change of shape rather than of spelling - Avalonia hands back
    /// storage items where WinForms hands back paths - but the content is the same set of files,
    /// and `IStorageItem.Path.LocalPath` is exactly the string WinForms would have given.
    /// </summary>
    [Fact]
    public void RewriteForView_ReadingTheDragPayload_BecomesTheStorageItemPaths()
    {
        var form = FormWith(("dropPanel", "Panel"));

        var result = Rewriter.RewriteForView(
            "var files = (string[])e.Data!.GetData(DataFormats.FileDrop)!;",
            form,
            Navigation(),
            new HandlerSignature("e", "DragEventArgs", ["dropPanel"]));

        Assert.Equal(
            ["var files = e.DataTransfer.TryGetFiles()!.Select(w2aFile => w2aFile.Path.LocalPath).ToArray();"],
            result.MigratedStatements);
        Assert.Contains("System.Linq", result.RequiredUsings);
    }

    /// <summary>
    /// Only FileDrop, and only into a `string[]`. Every other format is a different payload with
    /// a different shape, and there is no reason to guess which.
    /// </summary>
    [Theory]
    [InlineData("var text = (string)e.Data!.GetData(DataFormats.Text)!;")]
    [InlineData("var files = (object[])e.Data!.GetData(DataFormats.FileDrop)!;")]
    public void RewriteForView_ADragPayloadOfAnotherShape_IsNotMigrated(string body)
    {
        var form = FormWith(("dropPanel", "Panel"));

        var result = Rewriter.RewriteForView(
            body, form, Navigation(), new HandlerSignature("e", "DragEventArgs", ["dropPanel"]));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// WinForms' DragDropEffects has members Avalonia's does not, and emitting one would be a
    /// compile error in the generated project.
    /// </summary>
    [Fact]
    public void RewriteForView_DragEffectAvaloniaDoesNotHave_IsNotMigrated()
    {
        var form = FormWith(("dropPanel", "Panel"));

        var result = Rewriter.RewriteForView(
            "e.Effect = DragDropEffects.Scroll;",
            form,
            Navigation(),
            new HandlerSignature("e", "DragEventArgs", ["dropPanel"]));

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Non-visual components emitted as real fields -------------------------------------

    /// <summary>
    /// These components are the same .NET type they were in WinForms, so anything hanging off one
    /// is ordinary .NET - which is why there is no per-member catalog for them, and why a nested
    /// path like `process1.StartInfo.FileName` works for exactly the same reason.
    /// </summary>
    [Fact]
    public void RewriteForView_ComponentMembers_PassThroughUnchanged()
    {
        var form = FormWith(("worker1", "BackgroundWorker"), ("process1", "Process"), ("statusLabel", "Label"));
        var components = new HashSet<string>(StringComparer.Ordinal) { "worker1", "process1" };

        var result = Rewriter.RewriteForView(
            """
            this.process1.StartInfo.FileName = "dotnet";
            this.worker1.RunWorkerAsync();
            this.statusLabel.Text = this.worker1.IsBusy.ToString();
            """,
            form,
            Navigation(),
            componentFields: components);

        Assert.Equal(
            [
                "process1.StartInfo.FileName = \"dotnet\";",
                "worker1.RunWorkerAsync();",
                "statusLabel.Text = worker1.IsBusy.ToString();",
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// A component with no field is a component the plan decided not to emit - naming it would
    /// produce code referring to something that does not exist.
    /// </summary>
    [Fact]
    public void RewriteForView_ComponentWithNoField_IsNotMigrated()
    {
        var form = FormWith(("worker1", "BackgroundWorker"));

        var result = Rewriter.RewriteForView("this.worker1.RunWorkerAsync();", form, Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// The arguments of a component call still go through the ordinary expression path, so one
    /// that reaches for a WinForms API stops the translation like anywhere else.
    /// </summary>
    [Fact]
    public void RewriteForView_ComponentCallWithAnUntranslatableArgument_IsNotMigrated()
    {
        var form = FormWith(("worker1", "BackgroundWorker"), ("treeView1", "TreeView"));
        var components = new HashSet<string>(StringComparer.Ordinal) { "worker1" };

        var result = Rewriter.RewriteForView(
            "this.worker1.ReportProgress(this.treeView1.Nodes.Count);",
            form,
            Navigation(),
            componentFields: components);

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Helper methods --------------------------------------------------------------------

    /// <summary>
    /// A helper is callable once the plan has promoted it, and not before - which is what the
    /// planner's fixed point turns into "not until its own body translated".
    /// </summary>
    [Fact]
    public void RewriteForView_CallToAPromotedHelper_IsTranslated()
    {
        var form = FormWith(("statusLabel", "Label"));
        var helpers = new Dictionary<string, HelperCallInfo>(StringComparer.Ordinal)
        {
            ["SetBusy"] = new(ParameterCount: 1, IsAsync: false),
            ["Describe"] = new(ParameterCount: 1, IsAsync: false),
        };

        var result = Rewriter.RewriteForView(
            """
            SetBusy(true);
            this.statusLabel.Text = Describe(1);
            """,
            form,
            Navigation(),
            promotedHelpers: helpers);

        Assert.Equal(
            ["SetBusy(true);", "statusLabel.Text = Describe(1);"],
            result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_CallToAHelperThatWasNotPromoted_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView("SetBusy(true);", FormWith(), Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>An arity mismatch means this is not the helper the plan promoted.</summary>
    [Fact]
    public void RewriteForView_HelperCalledWithTheWrongNumberOfArguments_IsNotMigrated()
    {
        var helpers = new Dictionary<string, HelperCallInfo>(StringComparer.Ordinal)
        {
            ["SetBusy"] = new(ParameterCount: 1, IsAsync: false),
        };

        var result = Rewriter.RewriteForView(
            "SetBusy(true, false);", FormWith(), Navigation(), promotedHelpers: helpers);

        Assert.Empty(result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_CallToAnAsyncHelper_IsAwaitedAndTurnsTheCallerAsync()
    {
        var helpers = new Dictionary<string, HelperCallInfo>(StringComparer.Ordinal)
        {
            ["WarnAndReset"] = new(ParameterCount: 0, IsAsync: true),
        };

        var result = Rewriter.RewriteForView(
            "this.WarnAndReset();", FormWith(), Navigation(), promotedHelpers: helpers);

        Assert.Equal(["await WarnAndReset();"], result.MigratedStatements);
        Assert.True(result.RequiresAsync);
    }

    /// <summary>
    /// Awaiting inside a larger expression needs precedence handling this rewriter deliberately
    /// avoids, so an async helper is callable as a statement and nowhere else.
    /// </summary>
    [Fact]
    public void RewriteForView_AsyncHelperUsedAsAValue_IsNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"));
        var helpers = new Dictionary<string, HelperCallInfo>(StringComparer.Ordinal)
        {
            ["Describe"] = new(ParameterCount: 0, IsAsync: true),
        };

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = Describe();", form, Navigation(), promotedHelpers: helpers);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>A helper body sees its parameters as ordinary locals, and nothing else.</summary>
    [Fact]
    public void RewriteForHelper_ParametersAreInScope()
    {
        var form = FormWith(("startButton", "Button"));

        var result = Rewriter.RewriteForHelper(
            new HelperMethodSignature("void", "(bool busy)", ["busy"], "this.startButton.Enabled = !busy;", IsAsync: false),
            form,
            new ViewRewriteContext());

        Assert.Equal(["startButton.IsEnabled = !busy;"], result.MigratedStatements);
        Assert.True(result.IsComplete);
    }

    /// <summary>A helper has no sender or EventArgs, so a body reaching for one cannot translate.</summary>
    [Fact]
    public void RewriteForHelper_BodyUsingEventArgs_IsNotMigrated()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForHelper(
            new HelperMethodSignature("void", "()", [], "this.statusLabel.Text = e.ProgressPercentage.ToString();", IsAsync: false),
            form,
            new ViewRewriteContext());

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Control methods that take an argument ---------------------------------------------

    /// <summary>
    /// Avalonia has no AppendText; appending to Text is what it does to the contents. The
    /// argument goes through the ordinary expression path like any other.
    /// </summary>
    [Fact]
    public void RewriteForView_AppendText_BecomesAnAppendToTheTextProperty()
    {
        var form = FormWith(("logTextBox", "TextBox"), ("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView(
            "this.logTextBox.AppendText(this.nameTextBox.Text + Environment.NewLine);", form);

        Assert.Equal(
            ["logTextBox.Text += (nameTextBox.Text ?? string.Empty) + Environment.NewLine;"],
            result.MigratedStatements);
    }

    /// <summary>
    /// A fallback control carries the call when its template exposes the member the *translation*
    /// touches - `Text` - even though the template has no AppendText of its own.
    /// </summary>
    [Fact]
    public void RewriteForView_AppendTextOnAFallbackControl_UsesTheTemplatesTextProperty()
    {
        var form = FormWith(("notesRichTextBox", "RichTextBox"));

        var result = Rewriter.RewriteForView("this.notesRichTextBox.AppendText(\"done\");", form);

        Assert.Equal(["notesRichTextBox.Text += \"done\";"], result.MigratedStatements);
    }

    /// <summary>An overload with a different arity is a different method.</summary>
    [Fact]
    public void RewriteForView_ControlMethodCalledWithTheWrongArity_IsNotMigrated()
    {
        var form = FormWith(("logTextBox", "TextBox"));

        var result = Rewriter.RewriteForView("this.logTextBox.Clear(true);", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>The argument is translated, so one reaching a WinForms API refuses the call.</summary>
    [Fact]
    public void RewriteForView_AppendTextWithAnUntranslatableArgument_IsNotMigrated()
    {
        var form = FormWith(("logTextBox", "TextBox"), ("treeView1", "TreeView"));

        var result = Rewriter.RewriteForView(
            "this.logTextBox.AppendText(this.treeView1.Nodes.Count.ToString());", form);

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Form lifetime, message boxes, and blocking calls -----------------------------------

    [Fact]
    public void RewriteForView_Activate_IsTranslatedOnAWindow()
    {
        var result = Rewriter.RewriteForView("this.Activate();", FormWith(), Navigation());

        Assert.Equal(["Activate();"], result.MigratedStatements);
    }

    /// <summary>
    /// Avalonia's UserControl has no Close/Show/Activate at all, so emitting them into a converted
    /// UserControl would not compile - which is what used to happen.
    /// </summary>
    [Theory]
    [InlineData("this.Close();")]
    [InlineData("this.Activate();")]
    public void RewriteForView_WindowOnlyLifetimeCall_IsNotMigratedInAUserControl(string body)
    {
        var result = Rewriter.RewriteForView(body, FormWith(), Navigation(hostIsWindow: false));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// `Show()` is the one that has an answer on both hosts: on a WinForms control it always meant
    /// `Visible = true`, which is exactly what it has to mean on a UserControl here.
    /// </summary>
    [Fact]
    public void RewriteForView_ShowInAUserControl_BecomesAVisibilityWrite()
    {
        var result = Rewriter.RewriteForView("this.Show();", FormWith(), Navigation(hostIsWindow: false));

        Assert.Equal(["IsVisible = true;"], result.MigratedStatements);
    }

    /// <summary>
    /// The owner overloads put the form first, and the translated call supplies its own owner.
    /// Stripping only a literal `this` is what keeps the arity unambiguous.
    /// </summary>
    [Fact]
    public void RewriteForView_MessageBoxWithAnOwner_DropsTheOwnerArgument()
    {
        var form = FormWith(("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView(
            "MessageBox.Show(this, $\"Hello, {this.nameTextBox.Text}!\", \"Demo\");", form);

        Assert.Equal(
            ["await MessageBoxFallback.ShowAsync(this, $\"Hello, {(nameTextBox.Text ?? string.Empty)}!\", \"Demo\");"],
            result.MigratedStatements);
        Assert.True(result.RequiresAsync);
    }

    /// <summary>
    /// The buttons overloads return a DialogResult the caller branches on, and inventing an answer
    /// would change what the original did - so the same arity must still refuse without an owner.
    /// </summary>
    [Fact]
    public void RewriteForView_MessageBoxWithButtons_IsStillNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            "MessageBox.Show(\"Sure?\", \"Demo\", MessageBoxButtons.YesNo);", FormWith());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>Blocking the UI thread is what the original did; faithful is the bar, not wise.</summary>
    [Fact]
    public void RewriteForView_ThreadSleep_PassesThrough()
    {
        var result = Rewriter.RewriteForView("Thread.Sleep(100);", FormWith());

        Assert.Equal(["Thread.Sleep(100);"], result.MigratedStatements);
    }

    // ---- ErrorProvider ----------------------------------------------------------------------

    /// <summary>
    /// The one translation whose result is a *static* call on a fallback type: the WinForms
    /// component has no element at all, and its Avalonia counterpart is an attached property set
    /// from outside.
    /// </summary>
    [Fact]
    public void RewriteForView_SetError_BecomesAStaticCallOnTheBundledFallback()
    {
        var form = FormWith(("errorProvider1", "ErrorProvider"), ("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView(
            "this.errorProvider1.SetError(this.nameTextBox, \"Required.\");", form);

        Assert.Equal(["ErrorProviderFallback.SetError(nameTextBox, \"Required.\");"], result.MigratedStatements);
        Assert.Contains("ErrorProviderFallback", result.RequiredFallbackKeys);
    }

    /// <summary>
    /// The first argument has to be a control the AXAML actually names - otherwise the generated
    /// View has no field to hand the fallback.
    /// </summary>
    [Fact]
    public void RewriteForView_SetErrorOnSomethingWithNoElement_IsNotMigrated()
    {
        var form = FormWith(("errorProvider1", "ErrorProvider"), ("timer1", "Timer"));

        var result = Rewriter.RewriteForView(
            "this.errorProvider1.SetError(this.timer1, \"Required.\");", form);

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Colours ----------------------------------------------------------------------------

    /// <summary>
    /// WinForms writes a Color, Avalonia wants a brush - and the colour itself goes through the
    /// very same evaluator and formatter the designer path uses, so a colour written in a handler
    /// and the same colour written in the designer cannot come out differently.
    /// </summary>
    [Fact]
    public void RewriteForView_ColorProperties_BecomeBrushes()
    {
        var form = FormWith(("statusLabel", "Label"), ("panel1", "Panel"));

        var result = Rewriter.RewriteForView(
            """
            this.statusLabel.ForeColor = Color.Red;
            this.panel1.BackColor = SystemColors.Control;
            """,
            form);

        Assert.Equal(
            [
                "statusLabel.Foreground = new SolidColorBrush(Color.Parse(\"#FFFF0000\"));",
                "panel1.Background = new SolidColorBrush(Color.Parse(\"#FFF0F0F0\"));",
            ],
            result.MigratedStatements);
        Assert.Contains("Avalonia.Media", result.RequiredUsings);
    }

    /// <summary>
    /// Gated on the element, through the same table AxamlEmitter consults: a Panel has a
    /// Background but no Foreground, and writing one that is not there is a compile error in the
    /// generated project.
    /// </summary>
    [Fact]
    public void RewriteForView_ForeColorOnAPanel_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView("this.panel1.ForeColor = Color.Red;", FormWith(("panel1", "Panel")));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>A PictureBox maps to an Image, which carries no styling at all.</summary>
    [Fact]
    public void RewriteForView_ColorOnAnElementWithNoStyling_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            "this.pictureBox1.BackColor = Color.Red;", FormWith(("pictureBox1", "PictureBox")));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A fallback control gets a style group exactly when its bundled template exposes every
    /// member the group is made of - the templates ship in this repo, so that is a known fact.
    /// RichTextBoxFallback derives from Avalonia's TextBox and therefore has a Background.
    /// </summary>
    [Fact]
    public void RewriteForView_ColorOnAFallbackThatHasABackground_IsMigrated()
    {
        var result = Rewriter.RewriteForView(
            "this.notesRichTextBox.BackColor = Color.Red;", FormWith(("notesRichTextBox", "RichTextBox")));

        Assert.Single(result.MigratedStatements);
        Assert.StartsWith("notesRichTextBox.Background = ", result.MigratedStatements[0]);
    }

    /// <summary>
    /// ...and a group the template does not have is still refused. ErrorProviderFallback is not
    /// a Control at all - it is an attached-property holder - so nothing styles it.
    /// </summary>
    [Fact]
    public void RewriteForView_ColorOnAFallbackWithNoStyleSurface_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            "this.errorProvider1.BackColor = Color.Red;", FormWith(("errorProvider1", "ErrorProvider")));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A seed assigned before the dialog is shown. WinForms says it as an assignment to the
    /// component; Avalonia's replacement takes it as an argument - so the statement emits nothing
    /// of its own and the value turns up in the call. Before this, it was refused, and because
    /// the body translation is a prefix that took the whole rest of the handler with it.
    /// </summary>
    [Fact]
    public void RewriteForView_ColorDialogSeededBeforeShowing_IsFoldedIntoTheCall()
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("plainPanel", "Panel"));

        var result = Rewriter.RewriteForView(
            """
            this.colorDialog1.Color = Color.Red;
            if (this.colorDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.plainPanel.BackColor = this.colorDialog1.Color;
            }
            """,
            form,
            Navigation());

        var body = string.Join("\n", result.MigratedStatements);
        Assert.Contains("ColorDialogFallback.ShowAsync(this, Color.Parse(", body);
        Assert.Contains("plainPanel.Background = new SolidColorBrush(colorDialog1Color);", body);

        // The whole handler came across - the seed line no longer truncates it.
        Assert.Equal("", result.RemainingBody);
    }

    /// <summary>
    /// A WinForms Font is one value; the bundled FontChoice is the four Avalonia properties it
    /// becomes, read off whichever control the handler took it from.
    /// </summary>
    [Fact]
    public void RewriteForView_FontDialogSeededFromAControl_IsFoldedIntoTheCall()
    {
        var form = FormWith(
            ("fontDialog1", "FontDialog"), ("notesRichTextBox", "RichTextBox"), ("headerLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            this.fontDialog1.Font = this.headerLabel.Font;
            if (this.fontDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.notesRichTextBox.Font = this.fontDialog1.Font;
            }
            """,
            form,
            Navigation());

        Assert.Contains(
            "FontDialogFallback.ShowAsync(this, new FontChoice(headerLabel.FontFamily, headerLabel.FontSize, "
            + "headerLabel.FontWeight, headerLabel.FontStyle))",
            string.Join("\n", result.MigratedStatements));
        Assert.Equal("", result.RemainingBody);
    }

    /// <summary>
    /// A seed the translation cannot express still refuses, rather than being swallowed. The
    /// rewriter has no way to report a dropped value, so absorbing one silently would be worse
    /// than the truncation it causes.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogSeedItCannotTranslate_IsNotSwallowed()
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("plainPanel", "Panel"));

        var result = Rewriter.RewriteForView(
            "this.colorDialog1.Color = SomeHelper.PickAColour();", form, Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// An absorbed seed is only carried by the dialog call that spends it. When the prefix stops
    /// before that call, the seed statement emitted nothing and the remainder starts after it - so
    /// it vanished from both the code and the TODO comment. It has to stay with the remainder.
    /// </summary>
    [Theory]
    [InlineData("SomeHelper.PrepareTheDialog();\nif (this.colorDialog1.ShowDialog(this) == DialogResult.OK) { }")]
    [InlineData("this.plainPanel.Tag = SomeHelper.Unknown();")]
    // Seeding a dialog another handler opens: there is no call here to carry it at all.
    [InlineData("")]
    public void RewriteForView_SeedWhoseDialogCallDidNotTranslate_StaysInTheRemainder(string rest)
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("plainPanel", "Panel"));

        var result = Rewriter.RewriteForView(
            "this.plainPanel.Visible = true;\nthis.colorDialog1.Color = Color.Red;\n" + rest, form, Navigation());

        Assert.Equal(["plainPanel.IsVisible = true;"], result.MigratedStatements);
        Assert.StartsWith("this.colorDialog1.Color = Color.Red;", result.RemainingBody);
    }

    /// <summary>A colour the evaluator cannot resolve to a literal is refused, as in the AXAML.</summary>
    [Fact]
    public void RewriteForView_ComputedColor_IsNotMigrated()
    {
        var form = FormWith(("panel1", "Panel"), ("other", "Panel"));

        var result = Rewriter.RewriteForView("this.panel1.BackColor = Color.FromName(this.other.Name);", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// Another control's colour is read where it means the same: WinForms' BackColor is ambient,
    /// so it goes through the helper that walks up to the colour that shows.
    /// </summary>
    [Fact]
    public void RewriteForView_AnotherControlsBackColor_IsTheAmbientColour()
    {
        var form = FormWith(("panel1", "Panel"), ("other", "Panel"));

        var result = Rewriter.RewriteForView("this.panel1.BackColor = this.other.BackColor;", form);

        Assert.Equal(["panel1.Background = AmbientBackColorFallback.Of(other);"], result.MigratedStatements);
    }

    // ---- The dialogs Avalonia has nothing for ------------------------------------------------

    /// <summary>
    /// Either operand order. `DialogResult.OK == dlg.ShowDialog()` is textually different and
    /// means exactly the same thing; the form-navigation matcher next door has always read both,
    /// and the two dialog families accepting only one was forgetfulness rather than a decision.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogResultOnTheLeftOfTheComparison_IsStillMatched()
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("panel1", "Panel"));

        var result = Rewriter.RewriteForView(
            """
            if (DialogResult.OK == this.colorDialog1.ShowDialog(this))
            {
                this.panel1.BackColor = this.colorDialog1.Color;
            }
            """,
            form,
            Navigation());

        Assert.Contains("ColorDialogFallback.ShowAsync(this) is { } colorDialog1Color", Assert.Single(result.MigratedStatements));
    }

    /// <summary>
    /// The guard-clause shape, which is the one real widening here.
    /// </summary>
    /// <remarks>
    /// Equivalent because C# definite assignment says so: the then-branch is an unconditional
    /// return, so the picked value is assigned at every statement the guard falls through to. That
    /// is why the selection may outlive the branch here and nowhere else in this class.
    /// </remarks>
    [Fact]
    public void RewriteForView_DialogGuardClause_LeavesTheSelectionInScopeForTheRestOfTheBody()
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("panel1", "Panel"));

        var result = Rewriter.RewriteForView(
            """
            if (this.colorDialog1.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            this.panel1.BackColor = this.colorDialog1.Color;
            """,
            form,
            Navigation());

        Assert.Equal(
            [
                """
                if (await ColorDialogFallback.ShowAsync(this) is not { } colorDialog1Color)
                {
                    return;
                }
                """,
                "panel1.Background = new SolidColorBrush(colorDialog1Color);",
            ],
            result.MigratedStatements.Select(m => m.Replace("\r\n", "\n")));

        Assert.True(result.RequiresAsync);
        Assert.Contains("ColorDialogFallback", result.RequiredFallbackKeys);
    }

    /// <summary>The same shape serves the file dialogs, whose pattern is a list rather than a value.</summary>
    [Fact]
    public void RewriteForView_FileDialogGuardClause_IsMatchedToo()
    {
        var form = FormWith(("openFileDialog1", "OpenFileDialog"), ("pathTextBox", "TextBox"));

        var result = Rewriter.RewriteForView(
            """
            if (this.openFileDialog1.ShowDialog() != DialogResult.OK)
            {
                return;
            }

            this.pathTextBox.Text = this.openFileDialog1.FileName;
            """,
            form,
            Navigation());

        Assert.Contains("is not [var openFileDialog1File, ..]", result.MigratedStatements[0]);
        Assert.Contains("openFileDialog1File.Path.LocalPath", result.MigratedStatements[1]);
    }

    /// <summary>
    /// Inside a nested block the guard would leak its selection into the statements after that
    /// block, which is not what the original said - so there it refuses and the prefix rule takes
    /// over.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogGuardInsideANestedBlock_Refuses()
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("panel1", "Panel"), ("useDialog", "CheckBox"));

        var result = Rewriter.RewriteForView(
            """
            if (this.useDialog.Checked)
            {
                if (this.colorDialog1.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                this.panel1.BackColor = this.colorDialog1.Color;
            }
            """,
            form,
            Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A branch that does anything besides return is not a guard - it is a branch, and translating
    /// it would mean translating what it does.
    /// </summary>
    [Theory]
    [InlineData("return false;")]
    [InlineData("this.panel1.BackColor = System.Drawing.Color.Red; return;")]
    public void RewriteForView_DialogGuardWhoseBranchIsNotABareReturn_Refuses(string branchBody)
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("panel1", "Panel"));

        var result = Rewriter.RewriteForView(
            $$"""
            if (this.colorDialog1.ShowDialog(this) != DialogResult.OK)
            {
                {{branchBody}}
            }

            this.panel1.BackColor = this.colorDialog1.Color;
            """,
            form,
            Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// An `else` means the cancel path does something, which the guard shape has nowhere to put.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogGuardWithAnElse_Refuses()
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("panel1", "Panel"));

        var result = Rewriter.RewriteForView(
            """
            if (this.colorDialog1.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }
            else
            {
                return;
            }
            """,
            form,
            Navigation());

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// Reading the dialog after a *normal* if still refuses: the WinForms field keeps the last
    /// pick even after Cancel, and here there is nothing to keep it.
    /// </summary>
    [Fact]
    public void RewriteForView_DialogReadAfterAPlainIf_StillRefuses()
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("panel1", "Panel"));

        var result = Rewriter.RewriteForView(
            """
            if (this.colorDialog1.ShowDialog(this) == DialogResult.OK)
            {
            }

            this.panel1.BackColor = this.colorDialog1.Color;
            """,
            form,
            Navigation());

        Assert.Single(result.MigratedStatements);
    }

    /// <summary>
    /// Same shape as the file dialogs, for the same reason: the Avalonia replacement returns the
    /// choice instead of being an object you ask afterwards. A plain `is { }` pattern, because
    /// these return one nullable value rather than a list.
    /// </summary>
    [Fact]
    public void RewriteForView_ColorDialog_IsInlinedAndItsResultBecomesABrush()
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("panel1", "Panel"));

        var result = Rewriter.RewriteForView(
            """
            if (this.colorDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.panel1.BackColor = this.colorDialog1.Color;
            }
            """,
            form,
            Navigation());

        Assert.Equal(
            """
            if (await ColorDialogFallback.ShowAsync(this) is { } colorDialog1Color)
            {
                panel1.Background = new SolidColorBrush(colorDialog1Color);
            }
            """,
            Assert.Single(result.MigratedStatements).Replace("\r\n", "\n"));
        Assert.True(result.RequiresAsync);
        Assert.Contains("ColorDialogFallback", result.RequiredFallbackKeys);
    }

    /// <summary>
    /// One WinForms value, four Avalonia properties - a change of shape, and faithful because all
    /// four are written together so nothing observes a half-applied font.
    /// </summary>
    [Fact]
    public void RewriteForView_FontDialog_SetsAllFourFontProperties()
    {
        var form = FormWith(("fontDialog1", "FontDialog"), ("titleLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (this.fontDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.titleLabel.Font = this.fontDialog1.Font;
            }
            """,
            form,
            Navigation());

        var text = Assert.Single(result.MigratedStatements).Replace("\r\n", "\n");
        Assert.Contains("await FontDialogFallback.ShowAsync(this) is { } fontDialog1Font", text);
        Assert.Contains("titleLabel.FontFamily = fontDialog1Font.Family;", text);
        Assert.Contains("titleLabel.FontStyle = fontDialog1Font.Style;", text);
        Assert.Contains("FontDialogFallback", result.RequiredFallbackKeys);
    }

    /// <summary>The selection is a pattern variable, so it cannot outlive its branch.</summary>
    [Fact]
    public void RewriteForView_ColorUsedAfterTheDialogBranch_IsNotMigrated()
    {
        var form = FormWith(("colorDialog1", "ColorDialog"), ("panel1", "Panel"));

        var result = Rewriter.RewriteForView(
            """
            if (this.colorDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.panel1.BackColor = this.colorDialog1.Color;
            }

            this.panel1.BackColor = this.colorDialog1.Color;
            """,
            form,
            Navigation());

        Assert.Single(result.MigratedStatements);
        Assert.Contains("colorDialog1.Color", result.RemainingBody);
    }

    // ---- The two-button message boxes ---------------------------------------------------------

    /// <summary>
    /// Structurally the converted-dialog contract again: the whole comparison collapses into one
    /// awaited call returning a bool, because the dialog on the other end is one this repo ships.
    /// </summary>
    [Theory]
    [InlineData("MessageBoxButtons.YesNo", "DialogResult.Yes", "await MessageBoxFallback.ShowYesNoAsync(this, \"Sure?\", \"Demo\")")]
    [InlineData("MessageBoxButtons.YesNo", "DialogResult.No", "!await MessageBoxFallback.ShowYesNoAsync(this, \"Sure?\", \"Demo\")")]
    [InlineData("MessageBoxButtons.OKCancel", "DialogResult.OK", "await MessageBoxFallback.ShowOkCancelAsync(this, \"Sure?\", \"Demo\")")]
    public void RewriteForView_TwoButtonMessageBox_CollapsesIntoOneAwaitedCall(string buttons, string result, string expected)
    {
        var form = FormWith(("agreeCheckBox", "CheckBox"));

        var rewritten = Rewriter.RewriteForView(
            $"this.agreeCheckBox.Checked = MessageBox.Show(\"Sure?\", \"Demo\", {buttons}) == {result};", form);

        Assert.Equal([$"agreeCheckBox.IsChecked = {expected};"], rewritten.MigratedStatements);
        Assert.True(rewritten.RequiresAsync);
        Assert.Contains("MessageBoxFallback", rewritten.RequiredFallbackKeys);
    }

    /// <summary>
    /// YesNoCancel has its own entry point returning bool? - Yes true, No false, Cancel null - so
    /// the two-button methods keep returning a plain bool. AbortRetryIgnore still maps onto
    /// nothing this obviously, and refuses.
    /// </summary>
    [Fact]
    public void RewriteForView_ThreeWayMessageBox_YesNoCancelIsABoolQuestion()
    {
        var form = FormWith(("agreeCheckBox", "CheckBox"));

        var yesNoCancel = Rewriter.RewriteForView(
            "this.agreeCheckBox.Checked = MessageBox.Show(\"Sure?\", \"Demo\", MessageBoxButtons.YesNoCancel) == DialogResult.Yes;",
            form);
        Assert.Equal(
            ["agreeCheckBox.IsChecked = await MessageBoxFallback.ShowYesNoCancelAsync(this, \"Sure?\", \"Demo\") == true;"],
            yesNoCancel.MigratedStatements);

        var abortRetryIgnore = Rewriter.RewriteForView(
            "this.agreeCheckBox.Checked = MessageBox.Show(\"Sure?\", \"Demo\", MessageBoxButtons.AbortRetryIgnore) == DialogResult.Retry;",
            form);
        Assert.Empty(abortRetryIgnore.MigratedStatements);
    }

    /// <summary>
    /// A local at the end of a partial prefix is dropped - its users are exactly the statements
    /// that did not translate. What it *recorded* goes with it: an awaited message box made the
    /// method async and pulled in the template, and keeping that after the statement was gone left
    /// an `async` method with nothing to await (CS1998) in a project that must build warning-free.
    /// </summary>
    [Fact]
    public void RewriteForView_TrailingLocalDropped_TakesItsAsyncAndTemplateWithIt()
    {
        var form = FormWith(("agreeCheckBox", "CheckBox"));

        var result = Rewriter.RewriteForView(
            "this.agreeCheckBox.Checked = true;\n" +
            "var sure = MessageBox.Show(\"Sure?\", \"Demo\", MessageBoxButtons.YesNo) == DialogResult.Yes;\n" +
            "SomethingThatDoesNotTranslate(sure);",
            form);

        Assert.Equal(["agreeCheckBox.IsChecked = true;"], result.MigratedStatements);
        Assert.False(result.RequiresAsync);
        Assert.DoesNotContain("MessageBoxFallback", result.RequiredFallbackKeys);
    }

    /// <summary>
    /// Confirm-on-close, the canonical WinForms shape. There is no statement-level translation of
    /// it - Avalonia reads `e.Cancel` when the handler first awaits, and nothing to ask before
    /// then is synchronous - so the whole body is rewritten into the Avalonia idiom: cancel,
    /// await, and on "yes" close again from code, guarded so the second pass falls through.
    /// </summary>
    [Fact]
    public void RewriteForView_CloseConfirmation_IsRewrittenIntoTheAvaloniaIdiom()
    {
        var result = Rewriter.RewriteForView(
            "e.Cancel = MessageBox.Show(\"Sure?\", \"Demo\", MessageBoxButtons.YesNo) == DialogResult.No;",
            FormWith(),
            Navigation(),
            new HandlerSignature("e", "WindowClosingEventArgs", SourceControlFieldNames: []));

        var body = Assert.Single(result.MigratedStatements);
        Assert.Contains("if (w2aForceClose)", body);
        Assert.Contains("e.Cancel = true;", body);
        Assert.Contains("var w2aClosing = await MessageBoxFallback.ShowYesNoAsync(this, \"Sure?\", \"Demo\");", body);
        Assert.Contains("w2aForceClose = true;", body);
        Assert.Contains("Close();", body);
        Assert.True(result.RequiresAsync);
        Assert.True(result.RequiresCloseGuard);
        Assert.True(result.IsComplete);
    }

    /// <summary>
    /// The statements around the confirmation still run exactly once per close attempt, in their
    /// original order - the guard returns immediately on the second pass, so the tail inside the
    /// branch is not a second copy of the one outside it, it is the other path through the same
    /// attempt.
    /// </summary>
    [Fact]
    public void RewriteForView_CloseConfirmationWithATail_RunsTheTailOnBothPaths()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (this.statusLabel.Text == "busy")
            {
                e.Cancel = MessageBox.Show("Sure?", "Demo", MessageBoxButtons.YesNo) == DialogResult.No;
            }

            this.statusLabel.Text = "bye";
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "WindowClosingEventArgs", SourceControlFieldNames: []));

        var body = Assert.Single(result.MigratedStatements);
        Assert.Equal(2, body.Split("statusLabel.Text = \"bye\";").Length - 1);
        Assert.True(result.IsComplete);
    }

    /// <summary>
    /// A tail that cannot be translated no longer takes the whole shape with it - it moves into a
    /// local function both paths call.
    /// </summary>
    /// <remarks>
    /// That indirection is the point rather than a detail. The confirmation runs the tail on two
    /// paths, so a remainder appended to the end of the method would sit on one of them only, and
    /// a human fixing it would silently leave the other broken. There is exactly one of it to edit.
    /// </remarks>
    [Fact]
    public void RewriteForView_CloseConfirmationWithAnUntranslatableTail_PutsItInALocalFunction()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            if (this.statusLabel.Text == "busy")
            {
                e.Cancel = MessageBox.Show("Sure?", "Demo", MessageBoxButtons.YesNo) == DialogResult.No;
            }

            this.statusLabel.SomethingElse();
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "WindowClosingEventArgs", SourceControlFieldNames: []));

        // Once on the path that asks, once on the path that does not - the two the original ran
        // its tail on.
        var body = Assert.Single(result.MigratedStatements);
        Assert.Equal(2, body.Split("w2aRemaining();").Length - 1);
        Assert.Equal("this.statusLabel.SomethingElse();", result.RemainingBody);
        Assert.Equal("w2aRemaining", result.Remainder?.LocalFunctionName);
        Assert.Empty(result.Remainder!.MigratedStatements);
    }

    /// <summary>
    /// The part of the tail that does translate still comes across - it goes into the same local
    /// function, above the remainder, exactly as a partly-translated handler body would.
    /// </summary>
    [Fact]
    public void RewriteForView_CloseConfirmationWithAPartlyTranslatableTail_KeepsWhatItCan()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            e.Cancel = MessageBox.Show("Sure?", "Demo", MessageBoxButtons.YesNo) == DialogResult.No;
            this.statusLabel.Text = "bye";
            this.statusLabel.SomethingElse();
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "WindowClosingEventArgs", SourceControlFieldNames: []));

        Assert.Equal(["statusLabel.Text = \"bye\";"], result.Remainder?.MigratedStatements);
        Assert.Equal("this.statusLabel.SomethingElse();", result.RemainingBody);
    }

    /// <summary>
    /// Only the shape this converter can vouch for. A closing handler that awaits something which
    /// is *not* the cancel decision keeps refusing: rewriting it would invent control flow the
    /// original never had.
    /// </summary>
    [Fact]
    public void RewriteForView_ClosingHandlerAwaitingSomethingElse_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            "MessageBox.Show(\"Bye\");",
            FormWith(),
            Navigation(),
            new HandlerSignature("e", "WindowClosingEventArgs", SourceControlFieldNames: []));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>...and the prefix before it still comes across.</summary>
    [Fact]
    public void RewriteForView_ClosingHandler_KeepsThePrefixBeforeTheAsyncStatement()
    {
        var form = FormWith(("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            this.statusLabel.Text = "closing";
            MessageBox.Show("Bye");
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "WindowClosingEventArgs", SourceControlFieldNames: []));

        Assert.Equal(["statusLabel.Text = \"closing\";"], result.MigratedStatements);
        Assert.False(result.RequiresAsync);
    }

    /// <summary>
    /// A bundled template is not a Direct mapping, but it *is* ours - so what it exposes is a
    /// known fact rather than a guess, and a RichTextBox (a TextBox-derived fallback) really does
    /// inherit the four font properties a WinForms Font becomes.
    /// </summary>
    [Fact]
    public void RewriteForView_FontOntoAFallbackControl_IsTranslated()
    {
        var form = FormWith(("notesRichTextBox", "RichTextBox"), ("fontDialog1", "FontDialog"));

        var result = Rewriter.RewriteForView(
            """
            if (this.fontDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.notesRichTextBox.Font = this.fontDialog1.Font;
            }
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "RoutedEventArgs", SourceControlFieldNames: []));

        var body = Assert.Single(result.MigratedStatements);
        Assert.Contains("notesRichTextBox.FontFamily = fontDialog1Font.Family;", body);
        Assert.Contains("notesRichTextBox.FontSize = fontDialog1Font.Size;", body);
        Assert.True(result.IsComplete);
    }

    /// <summary>
    /// A template that does not expose the group keeps refusing - the table is a whitelist, and
    /// a font written onto an element that has none is an error in the generated project.
    /// </summary>
    [Fact]
    public void RewriteForView_FontOntoAFallbackThatDoesNotExposeIt_IsNotMigrated()
    {
        var form = FormWith(("toolStrip1", "ToolStrip"), ("fontDialog1", "FontDialog"));

        var result = Rewriter.RewriteForView(
            """
            if (this.fontDialog1.ShowDialog(this) == DialogResult.OK)
            {
                this.toolStrip1.Font = this.fontDialog1.Font;
            }
            """,
            form,
            Navigation(),
            new HandlerSignature("e", "RoutedEventArgs", SourceControlFieldNames: []));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// The plain renames the catalog was missing. Each one is a WinForms property whose Avalonia
    /// counterpart is the same thing under another name - and every one is checked against the
    /// real TextBox in WinFormsToAvalonia.Mapping.Tests, which is what makes adding them safe.
    /// </summary>
    [Theory]
    [InlineData("this.nameTextBox.Multiline = true;", "nameTextBox.AcceptsReturn = true;")]
    [InlineData("this.nameTextBox.ReadOnly = true;", "nameTextBox.IsReadOnly = true;")]
    [InlineData("this.nameTextBox.MaxLength = 40;", "nameTextBox.MaxLength = 40;")]
    [InlineData("this.nameTextBox.SelectionStart = 0;", "nameTextBox.SelectionStart = 0;")]
    public void RewriteForView_TextBoxProperty_IsRenamed(string body, string expected)
    {
        var result = Rewriter.RewriteForView(body, FormWith(("nameTextBox", "TextBox")));

        Assert.Equal([expected], result.MigratedStatements);
    }

    /// <summary>
    /// The first entry whose *value* has to be rewritten rather than just its name: WinForms holds
    /// a bool where Avalonia holds a two-valued enum. Both directions, because a half-translated
    /// pair would read back something the write never meant.
    /// </summary>
    [Fact]
    public void RewriteForView_WordWrap_BecomesTextWrapping()
    {
        var form = FormWith(("notesTextBox", "TextBox"), ("wrapCheckBox", "CheckBox"));

        var result = Rewriter.RewriteForView(
            """
            this.notesTextBox.WordWrap = this.wrapCheckBox.Checked;
            this.wrapCheckBox.Checked = this.notesTextBox.WordWrap;
            """,
            form);

        Assert.Equal(
            [
                "notesTextBox.TextWrapping = ((wrapCheckBox.IsChecked ?? false)) ? TextWrapping.Wrap : TextWrapping.NoWrap;",
                "wrapCheckBox.IsChecked = (notesTextBox.TextWrapping == TextWrapping.Wrap);",
            ],
            result.MigratedStatements);
        Assert.Contains("Avalonia.Media", result.RequiredUsings);
    }

    /// <summary>
    /// A compound operator reads the property as well as writing it. It used to refuse, because the
    /// read half cannot be spliced into a left-hand side - but it does not have to be: <c>a op= b</c>
    /// is <c>a = a op b</c>, and both halves translate on their own, the read converting back to
    /// the WinForms type and the write converting it on again.
    /// </summary>
    [Fact]
    public void RewriteForView_CompoundAssignmentToAConvertedValue_ExpandsIntoReadAndWrite()
    {
        var result = Rewriter.RewriteForView(
            "this.notesTextBox.WordWrap |= true;", FormWith(("notesTextBox", "TextBox")));

        Assert.Equal(
            ["notesTextBox.TextWrapping = (((notesTextBox.TextWrapping == TextWrapping.Wrap) | true)) ? TextWrapping.Wrap : TextWrapping.NoWrap;"],
            result.MigratedStatements);
    }

    /// <summary>
    /// The cross-thread idiom: ask whether marshalling is needed, then hand a delegate to the UI
    /// thread. Both halves have a one-to-one Dispatcher counterpart.
    /// </summary>
    [Fact]
    public void RewriteForView_InvokeRequiredAndInvoke_MarshalThroughTheDispatcher()
    {
        var form = FormWith(("statusLabel", "Label"));
        var helpers = new Dictionary<string, HelperCallInfo>(StringComparer.Ordinal)
        {
            ["ShowStatus"] = new(ParameterCount: 1, IsAsync: false),
        };

        var result = Rewriter.RewriteForView(
            """
            if (this.statusLabel.InvokeRequired)
            {
                this.Invoke(new Action(() => { this.statusLabel.Text = "busy"; }));
            }
            BeginInvoke((MethodInvoker)delegate { statusLabel.Text = "done"; });
            this.Invoke(new Action<string>(ShowStatus), new object[] { "x" });
            this.BeginInvoke(new Action(() => this.statusLabel.Text = "y"));
            """,
            form,
            Navigation(),
            promotedHelpers: helpers);

        Assert.Equal(
            [
                "if ((!Dispatcher.UIThread.CheckAccess()))\n{\n    Dispatcher.UIThread.Invoke(() =>\n    {\n        statusLabel.Text = \"busy\";\n    });\n}",
                "Dispatcher.UIThread.Post(() =>\n{\n    statusLabel.Text = \"done\";\n});",
                "Dispatcher.UIThread.Invoke(() => ShowStatus(\"x\"));",
                "Dispatcher.UIThread.Post(() =>\n{\n    statusLabel.Text = \"y\";\n});",
            ],
            result.MigratedStatements);
        Assert.Contains("Avalonia.Threading", result.RequiredUsings);
    }

    /// <summary>
    /// A delegate body runs on its own, so it translates whole or not at all - and a delegate
    /// that is not one of the recognised shapes (held in a local first) is not guessed at.
    /// </summary>
    [Fact]
    public void RewriteForView_InvokeWithAnUntranslatableBody_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            """
            this.Invoke(new Action(() => { this.statusLabel.Text = "a"; this.statusLabel.Image = null; }));
            """,
            FormWith(("statusLabel", "Label")));

        Assert.Empty(result.MigratedStatements);

        var viaLocal = Rewriter.RewriteForView(
            "MethodInvoker d = Refresh; this.Invoke(d);", FormWith(("statusLabel", "Label")));
        Assert.Empty(viaLocal.MigratedStatements);
    }

    /// <summary>The busy-cursor idiom, on the View and on a control.</summary>
    [Fact]
    public void RewriteForView_StockCursor_IsConstructedTheAvaloniaWay()
    {
        var result = Rewriter.RewriteForView(
            """
            this.Cursor = Cursors.WaitCursor;
            this.okButton.Cursor = Cursors.Hand;
            Cursor = Cursors.Default;
            """,
            FormWith(("okButton", "Button")));

        Assert.Equal(
            [
                "Cursor = new Cursor(StandardCursorType.Wait);",
                "okButton.Cursor = new Cursor(StandardCursorType.Hand);",
                "Cursor = Cursor.Default;",
            ],
            result.MigratedStatements);

        // No exact counterpart: refused rather than approximated.
        Assert.Empty(Rewriter.RewriteForView("this.Cursor = Cursors.VSplit;", FormWith()).MigratedStatements);
    }

    /// <summary><c>label1.Text += x</c> - the read null-guarded, the operand parenthesized.</summary>
    [Fact]
    public void RewriteForView_CompoundAssignmentToText_AppendsToTheTranslatedRead()
    {
        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text += \" - \" + string.Empty;\nthis.okButton.Text += \"!\";",
            FormWith(("statusLabel", "Label"), ("okButton", "Button")));

        Assert.Equal(
            [
                "statusLabel.Text = (statusLabel.Text ?? string.Empty) + (\" - \" + string.Empty);",
                "okButton.Content = (okButton.Content as string ?? string.Empty) + \"!\";",
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// The one thing WinForms code usually asks a TabControl. Provable because the
    /// TabPage → TabItem mapping is this converter's own: a non-null SelectedItem *is* a TabItem,
    /// because the conversion made every page one.
    /// </summary>
    [Fact]
    public void RewriteForView_SelectedTabText_ReadsTheSelectedItemsHeader()
    {
        var form = FormWith(("tabControl1", "TabControl"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = this.tabControl1.SelectedTab?.Text ?? string.Empty;", form);

        Assert.Equal(
            ["statusLabel.Text = ((tabControl1.SelectedItem as TabItem)?.Header as string) ?? string.Empty;"],
            result.MigratedStatements);
    }

    /// <summary>
    /// Only the `?.` form. WinForms' SelectedTab is non-null whenever the control has pages, so
    /// `SelectedTab.Text` throws on an empty TabControl - and any translation of it would quietly
    /// return an empty string instead, which is a different program.
    /// </summary>
    [Fact]
    public void RewriteForView_SelectedTabTextWithoutTheConditional_IsNotMigrated()
    {
        var form = FormWith(("tabControl1", "TabControl"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = this.tabControl1.SelectedTab.Text;", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>A `SelectedTab` on something that is not a TabControl is not this shape.</summary>
    [Fact]
    public void RewriteForView_SelectedTabOnAnotherControlType_IsNotMigrated()
    {
        var form = FormWith(("listBox1", "ListBox"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = this.listBox1.SelectedTab?.Text ?? string.Empty;", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A bundled template's <em>own</em> properties, which were invisible for as long as the
    /// member table existed - so a line touching one refused, not because there was nowhere to
    /// translate it, but because nobody had written the name down.
    /// </summary>
    [Theory]
    [InlineData("PropertyGrid", "propertyGrid1", "this.propertyGrid1.SelectedObject = null;", "propertyGrid1.SelectedObject = null;")]
    [InlineData("GroupBox", "groupBox1", "this.groupBox1.Text = \"Options\";", "groupBox1.Header = \"Options\";")]
    [InlineData("MaskedTextBox", "maskedTextBox1", "this.maskedTextBox1.Mask = \"000-000\";", "maskedTextBox1.Mask = \"000-000\";")]
    [InlineData("DomainUpDown", "domainUpDown1", "this.domainUpDown1.Wrap = true;", "domainUpDown1.Wrap = true;")]
    public void RewriteForView_FallbackTemplatesOwnProperty_IsTranslated(
        string winFormsType, string fieldName, string body, string expected)
    {
        var form = FormWith((fieldName, winFormsType), ("nameTextBox", "TextBox"));

        var result = Rewriter.RewriteForView(body, form);

        Assert.Equal([expected], result.MigratedStatements);
    }

    /// <summary>
    /// The table stays a whitelist: a property the template does not have is still refused, which
    /// is what keeps a fallback control from being written to at random.
    /// </summary>
    [Fact]
    public void RewriteForView_PropertyAFallbackTemplateDoesNotHave_IsNotMigrated()
    {
        var form = FormWith(("groupBox1", "GroupBox"));

        var result = Rewriter.RewriteForView("this.groupBox1.SelectedObject = null;", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A tree built at run time, which is most of what a Form_Load does to one. Avalonia's
    /// `ItemsControl.Items` is a real mutable collection and a `TreeViewItem.Header` is an
    /// `object`, so this has an exact counterpart - which is worth a test, because the converter
    /// refused it for a long time as "an application design decision".
    /// </summary>
    [Fact]
    public void RewriteForView_TreeNodesBuiltAtRunTime_BecomeTreeViewItems()
    {
        var form = FormWith(("itemsTreeView", "TreeView"));

        var result = Rewriter.RewriteForView(
            """
            this.itemsTreeView.Nodes.Clear();
            this.itemsTreeView.Nodes.Add("Documents");
            """,
            form);

        Assert.Equal(
            [
                "itemsTreeView.Items.Clear();",
                "itemsTreeView.Items.Add(new TreeViewItem { Header = \"Documents\" });",
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// WinForms hands back the node it just made, and Avalonia has no such call - so the one
    /// statement becomes the two it stood for, and the local is the same node either way.
    /// </summary>
    [Fact]
    public void RewriteForView_NodeReturnedByAdd_IsUsableAsAParent()
    {
        var form = FormWith(("itemsTreeView", "TreeView"));

        var result = Rewriter.RewriteForView(
            """
            var root = this.itemsTreeView.Nodes.Add("Reloaded");
            root.Nodes.Add("Child one");
            """,
            form);

        Assert.Equal(
            [
                "var root = new TreeViewItem { Header = \"Reloaded\" };\nitemsTreeView.Items.Add(root);",
                "root.Items.Add(new TreeViewItem { Header = \"Child one\" });",
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// Only a string header. A `TreeNode` carries an image index, a tag and children of its own,
    /// none of which a bare TreeViewItem has - so the shape is refused rather than half-translated.
    /// </summary>
    [Fact]
    public void RewriteForView_NodeBuiltFromATreeNodeObject_IsNotMigrated()
    {
        var form = FormWith(("itemsTreeView", "TreeView"));

        var result = Rewriter.RewriteForView(
            "this.itemsTreeView.Nodes.Add(new TreeNode(\"Documents\"));", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>`Nodes` on something that is not a TreeView is not this shape.</summary>
    [Fact]
    public void RewriteForView_NodesOnAnotherControlType_IsNotMigrated()
    {
        var form = FormWith(("listBox1", "ListBox"));

        var result = Rewriter.RewriteForView("this.listBox1.Nodes.Add(\"x\");", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A ListView that became a ListBox: a single-column item has an exact answer.
    /// </summary>
    [Fact]
    public void RewriteForView_ListViewItemsOnAListBoxMapping_BecomeListBoxItems()
    {
        var form = FormWith(("itemsListView", "ListView"));

        var result = Rewriter.RewriteForView(
            """
            this.itemsListView.Items.Clear();
            this.itemsListView.Items.Add(new ListViewItem("readme.txt"));
            """,
            form);

        Assert.Equal(
            [
                "itemsListView.Items.Clear();",
                "itemsListView.Items.Add(new ListBoxItem { Content = \"readme.txt\" });",
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// The same ListView in Details mode is a DataGrid, whose rows are data objects bound through
    /// columns - turning a ListViewItem into one would mean inventing a row type, so it refuses.
    /// </summary>
    [Fact]
    public void RewriteForView_ListViewItemsOnADataGridMapping_IsNotMigrated()
    {
        var form = FormWith(("itemsListView", "ListView"));
        form.Controls["itemsListView"].Properties["View"] = new PropertyValue.EnumMembers(["Details"]);

        var result = Rewriter.RewriteForView(
            "this.itemsListView.Items.Add(new ListViewItem(\"readme.txt\"));", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>A multi-column item has no counterpart on a ListBox either.</summary>
    [Fact]
    public void RewriteForView_MultiColumnListViewItem_IsNotMigrated()
    {
        var form = FormWith(("itemsListView", "ListView"));

        var result = Rewriter.RewriteForView(
            "this.itemsListView.Items.Add(new ListViewItem(new[] { \"readme.txt\", \"2 KB\" }));", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// Avalonia has no single ExpandAll, which is why this was written off as having no
    /// counterpart - but `ExpandSubTree` expands the item *and every descendant*, so running it
    /// over the root items is exactly what ExpandAll means.
    /// </summary>
    [Fact]
    public void RewriteForView_ExpandAll_BecomesExpandSubTreeOverTheRootItems()
    {
        var form = FormWith(("itemsTreeView", "TreeView"));

        var result = Rewriter.RewriteForView("this.itemsTreeView.ExpandAll();", form);

        Assert.Equal(
            [
                "foreach (var w2aNode in itemsTreeView.Items.OfType<TreeViewItem>())\n"
                + "{\n    itemsTreeView.ExpandSubTree(w2aNode);\n}",
            ],
            result.MigratedStatements);
        Assert.Contains("System.Linq", result.RequiredUsings);
    }

    /// <summary>`ExpandAll` on something that is not a TreeView is not this shape.</summary>
    [Fact]
    public void RewriteForView_ExpandAllOnAnotherControlType_IsNotMigrated()
    {
        var form = FormWith(("listBox1", "ListBox"));

        var result = Rewriter.RewriteForView("this.listBox1.ExpandAll();", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A HyperlinkButton really does track whether it has been visited - `LinkVisited` was called
    /// impossible for a long time on no evidence at all.
    /// </summary>
    [Fact]
    public void RewriteForView_LinkVisited_BecomesIsVisited()
    {
        var form = FormWith(("linkLabel1", "LinkLabel"));

        var result = Rewriter.RewriteForView("this.linkLabel1.LinkVisited = true;", form);

        Assert.Equal(["linkLabel1.IsVisited = true;"], result.MigratedStatements);
    }

    /// <summary>
    /// WinForms reports a clicked cell as an index pair; Avalonia reports the row and column
    /// objects. The row knows its own index; the column does not, and its OwningGrid is not
    /// public - so the index comes from asking the grid that raised the event.
    /// </summary>
    [Fact]
    public void RewriteForView_DataGridCellIndices_ComeFromTheRowAndTheGrid()
    {
        var form = FormWith(("dataGridView1", "DataGridView"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = $\"row {e.RowIndex}, column {e.ColumnIndex}\";",
            form,
            Navigation(),
            new HandlerSignature("e", "DataGridCellPointerPressedEventArgs", ["dataGridView1"]));

        Assert.Equal(
            ["statusLabel.Text = $\"row {e.Row.Index}, column {dataGridView1.Columns.IndexOf(e.Column)}\";"],
            result.MigratedStatements);
    }

    /// <summary>
    /// The column index needs the grid that raised the event, so a handler shared by several
    /// controls cannot have it - the same rule the pointer coordinates follow.
    /// </summary>
    [Fact]
    public void RewriteForView_DataGridColumnIndexOnASharedHandler_IsNotMigrated()
    {
        var form = FormWith(("dataGridView1", "DataGridView"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            "this.statusLabel.Text = e.ColumnIndex.ToString();",
            form,
            Navigation(),
            new HandlerSignature("e", "DataGridCellPointerPressedEventArgs", SourceControlFieldNames: []));

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Null-conditional and null-coalescing -------------------------------------------------

    /// <summary>
    /// `??` already went through the generic binary path; `?.` had no case at all. The receiver
    /// translating as an expression is what makes the rest safe - everything this rewriter can
    /// produce as a value is a plain BCL value.
    /// </summary>
    [Fact]
    public void RewriteForView_NullConditionalOnATranslatedValue_IsTranslated()
    {
        var form = FormWith(("nameTextBox", "TextBox"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView(
            """
            var trimmed = this.nameTextBox.Text?.Trim();
            this.statusLabel.Text = trimmed ?? "empty";
            """,
            form);

        Assert.Equal(
            [
                "var trimmed = (nameTextBox.Text ?? string.Empty)?.Trim();",
                "statusLabel.Text = trimmed ?? \"empty\";",
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// A control field is not a value, so `textBox1?.Text` is refused rather than quietly
    /// reinterpreted as the property path with the null-check dropped.
    /// </summary>
    [Fact]
    public void RewriteForView_NullConditionalOnAControlField_IsNotMigrated()
    {
        var form = FormWith(("nameTextBox", "TextBox"), ("statusLabel", "Label"));

        var result = Rewriter.RewriteForView("this.statusLabel.Text = this.nameTextBox?.Text;", form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// An argument in the chain could name a control, and the chain is copied verbatim - so the
    /// whole thing is refused rather than half-rewritten.
    /// </summary>
    [Fact]
    public void RewriteForView_NullConditionalCallWithArguments_IsNotMigrated()
    {
        var form = FormWith(("nameTextBox", "TextBox"), ("prefixBox", "TextBox"), ("agreeCheckBox", "CheckBox"));

        var result = Rewriter.RewriteForView(
            "this.agreeCheckBox.Checked = this.nameTextBox.Text?.StartsWith(this.prefixBox.Text) == true;", form);

        Assert.Empty(result.MigratedStatements);
    }

    // ---- CheckedListBox: the per-item tick ---------------------------------------------------

    private static RewrittenBody RewriteChecked(string body) =>
        Rewriter.RewriteForView(
            body,
            FormWith(("checkedListBox1", "CheckedListBox")),
            checkedLists: [new("checkedListBox1", "CheckedListBox1Items", "CheckedListBox1Item", "Demo.Models", ["a"])]);

    /// <summary>
    /// Both directions of the one shape, and both exact: the WinForms call named an index and a
    /// bool, and so does the translation - onto the row object that now carries the tick.
    /// </summary>
    [Fact]
    public void RewriteForView_SetItemChecked_WritesTheRowsTick()
    {
        var result = RewriteChecked("this.checkedListBox1.SetItemChecked(0, true);");

        Assert.Equal(["w2aViewModel.CheckedListBox1Items[0].IsChecked = true;"], result.MigratedStatements);
    }

    [Fact]
    public void RewriteForView_GetItemChecked_ReadsTheRowsTick()
    {
        var result = RewriteChecked(
            "this.statusLabel.Text = this.checkedListBox1.GetItemChecked(1).ToString();");

        Assert.Empty(result.MigratedStatements);

        // ...but as a condition, where no unknown control is involved, it really translates.
        var condition = RewriteChecked(
            "if (this.checkedListBox1.GetItemChecked(1))\n{\n    this.checkedListBox1.SetItemChecked(0, false);\n}");

        Assert.Contains(
            "if (w2aViewModel.CheckedListBox1Items[1].IsChecked)",
            Assert.Single(condition.MigratedStatements),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Without a plan the control is an ordinary ListBox and these calls mean nothing - which is
    /// also what happens to any other control type that happens to have a method of that name.
    /// </summary>
    [Fact]
    public void RewriteForView_SetItemCheckedWithNoPlan_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            "this.checkedListBox1.SetItemChecked(0, true);",
            FormWith(("checkedListBox1", "CheckedListBox")));

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// CheckedItems is a WinForms collection type. Handing back something that merely looks like
    /// one would let `.Add` or `.Count` compile against an object that is not it.
    /// </summary>
    [Fact]
    public void RewriteForView_CheckedItems_IsNotMigrated()
    {
        var result = RewriteChecked("this.statusLabel.Text = this.checkedListBox1.CheckedItems.Count.ToString();");

        Assert.Empty(result.MigratedStatements);
    }

    // ---- TableLayoutPanel cells ---------------------------------------------------------------

    /// <summary>A 2x1 panel of two labels in cells (0,0) and (1,0), and a button outside it.</summary>
    private static FormModel TableForm(Action<FormModel>? adjust = null)
    {
        var form = FormWith(("tableLayoutPanel1", "TableLayoutPanel"), ("label1", "Label"), ("label2", "Label"), ("button1", "Button"));
        var panel = form.Controls["tableLayoutPanel1"];
        panel.Children.Add(form.Controls["label1"]);
        panel.Children.Add(form.Controls["label2"]);
        form.Controls["label1"].DesignerTableCell = new TableCellPosition(0, 0);
        form.Controls["label2"].DesignerTableCell = new TableCellPosition(1, 0);
        adjust?.Invoke(form);
        return form;
    }

    private static RewrittenBody RewriteTable(string body, FormModel? form = null, string[]? senders = null) =>
        Rewriter.RewriteForView(
            body,
            form ?? TableForm(),
            signature: new HandlerSignature("e", "PointerPressedEventArgs", senders ?? ["label1", "label2"]));

    [Fact]
    public void RewriteForView_TableCells_ReadTheDesignersCell()
    {
        var result = RewriteTable("""
            var label = (Label)sender;
            var column = tableLayoutPanel1.GetColumn(label);
            this.label1.Text = tableLayoutPanel1.GetRow(this.label2).ToString();
            for (var i = 0; i < tableLayoutPanel1.Controls.Count; i++)
            {
                var cell = (Label)tableLayoutPanel1.Controls[i];
                cell.ForeColor = cell.BackColor;
            }
            """);

        Assert.Equal(
            [
                "var label = (TextBlock)sender!;",
                "var column = Grid.GetColumn(label);",
                "label1.Text = Grid.GetRow(label2).ToString();",
                "for (var i = 0; i < tableLayoutPanel1.Children.Count; i++)\n{\n    var cell = (TextBlock)tableLayoutPanel1.Children[i];\n    cell.Foreground = AmbientBackColorFallback.Of(cell);\n}",
            ],
            result.MigratedStatements.Select(s => s.ReplaceLineEndings("\n")));
    }

    /// <summary>
    /// Each refusal is a way the Avalonia answer could differ: a child the designer did not put in
    /// a cell (it reads 0, WinForms -1), a span or a later SetColumn, two children of different
    /// types (the cast could fail on one side only), a control outside the panel, and a position
    /// argument the lookup would evaluate once per child.
    /// </summary>
    [Theory]
    [InlineData("noCell", "var column = tableLayoutPanel1.GetColumn(this.label1);")]
    [InlineData("overridden", "var column = tableLayoutPanel1.GetColumn(this.label1);")]
    [InlineData("sameCell", "var label = tableLayoutPanel1.GetControlFromPosition(0, 0);")]
    [InlineData("mixed", "var label = (Label)tableLayoutPanel1.Controls[0];")]
    [InlineData("", "var column = tableLayoutPanel1.GetColumn(this.button1);")]
    [InlineData("", "var label = tableLayoutPanel1.GetControlFromPosition(i++, 0);")]
    [InlineData("", "var label = (Button)tableLayoutPanel1.Controls[0];")]
    public void RewriteForView_TableCells_RefuseWhatCouldDiffer(string variant, string statement)
    {
        var form = TableForm(form =>
        {
            var label1 = form.Controls["label1"];
            switch (variant)
            {
                case "noCell":
                    label1.DesignerTableCell = null;
                    break;
                case "overridden":
                    label1.TableCellOverridden = true;
                    break;
                case "sameCell":
                    form.Controls["label2"].DesignerTableCell = label1.DesignerTableCell;
                    break;
                case "mixed":
                    form.Controls["tableLayoutPanel1"].Children.Add(form.Controls["button1"]);
                    form.Controls["button1"].DesignerTableCell = new TableCellPosition(0, 1);
                    break;
            }
        });

        var result = RewriteTable("int i = 0;\nthis.label1.Text = \"x\";\n" + statement + "\nthis.label2.Text = \"y\";", form);

        Assert.Equal(["int i = 0;", "label1.Text = \"x\";"], result.MigratedStatements);
    }

    /// <summary>
    /// A colour read off a brush-local is a SolidColorBrush the body may write to later; a control's
    /// brush is only an IBrush, shared with the control - so a SolidBrush local takes a colour, never
    /// another control's.
    /// </summary>
    [Fact]
    public void RewriteForView_SolidBrushFromAControlsColour_IsNotMigrated()
    {
        var result = RewritePaint("var b = new SolidBrush(this.canvasPanel.BackColor);\ne.Graphics.FillRectangle(b, 0, 0, 1, 1);");

        Assert.Empty(result.MigratedStatements);
    }

    // ---- Paint handlers: Graphics -> DrawingContext ------------------------------------------

    private static RewrittenBody RewritePaint(string body) =>
        Rewriter.RewriteForView(
            body,
            FormWith(("canvasPanel", "Panel")),
            signature: new HandlerSignature("e", "PaintSurfaceEventArgs", ["canvasPanel"]));

    /// <summary>
    /// The two frameworks disagree on shape: WinForms names the operation twice (DrawEllipse
    /// outlines, FillEllipse fills) where Avalonia has one method taking both a brush and a pen,
    /// either of which may be null. The catalog is where that is written down.
    /// </summary>
    [Theory]
    [InlineData(
        "e.Graphics.DrawEllipse(Pens.Black, 1, 2, 3, 4);",
        "e.Context.DrawEllipse(null, new Pen(new SolidColorBrush(Color.Parse(\"#FF000000\"))), new Rect(1, 2, 3, 4));")]
    [InlineData(
        "e.Graphics.FillEllipse(Brushes.Black, 1, 2, 3, 4);",
        "e.Context.DrawEllipse(new SolidColorBrush(Color.Parse(\"#FF000000\")), null, new Rect(1, 2, 3, 4));")]
    [InlineData(
        "e.Graphics.DrawRectangle(Pens.Black, 1, 2, 3, 4);",
        "e.Context.DrawRectangle(null, new Pen(new SolidColorBrush(Color.Parse(\"#FF000000\"))), new Rect(1, 2, 3, 4));")]
    [InlineData(
        "e.Graphics.FillRectangle(Brushes.Black, 1, 2, 3, 4);",
        "e.Context.DrawRectangle(new SolidColorBrush(Color.Parse(\"#FF000000\")), null, new Rect(1, 2, 3, 4));")]
    [InlineData(
        "e.Graphics.DrawLine(Pens.Black, 1, 2, 3, 4);",
        "e.Context.DrawLine(new Pen(new SolidColorBrush(Color.Parse(\"#FF000000\"))), new Point(1, 2), new Point(3, 4));")]
    public void RewriteForView_GraphicsCall_BecomesTheDrawingContextEquivalent(string body, string expected)
    {
        var result = RewritePaint(body);

        Assert.Equal([expected], result.MigratedStatements);
        Assert.Contains("Avalonia.Media", result.RequiredUsings);
    }

    /// <summary>
    /// A pen the handler builds itself is built as the Avalonia object straight away: the
    /// <c>using</c> goes (Avalonia's Pen is not IDisposable - a CS1674 otherwise) but its scope stays,
    /// the width becomes the thickness, and GDI+'s dash pattern is spelled out in pen widths.
    /// </summary>
    [Fact]
    public void RewriteForView_PenLocalInAUsing_BecomesAnAvaloniaPenInABlock()
    {
        var result = RewritePaint("""
            using (var p = new Pen(Color.Black, 2))
            {
                e.Graphics.DrawLine(p, 1, 2, 3, 4);
                p.DashStyle = System.Drawing.Drawing2D.DashStyle.Dash;
                p.Width = 3;
                e.Graphics.DrawLine(p, 1, 2, 3, 4);
                p.DashStyle = DashStyle.Solid;
            }
            """);

        var statement = Assert.Single(result.MigratedStatements);
        Assert.Equal(
            """
            {
                var p = new Pen(new SolidColorBrush(Color.Parse("#FF000000")), 2);
                e.Context.DrawLine(p, new Point(1, 2), new Point(3, 4));
                p.DashStyle = new DashStyle(new double[] { 3, 1 }, 0);
                p.Thickness = 3;
                e.Context.DrawLine(p, new Point(1, 2), new Point(3, 4));
                p.DashStyle = null;
            }
            """.ReplaceLineEndings("\n"),
            statement);
        Assert.Empty(result.RemainingBody.Trim());
    }

    /// <summary>A brush local fills, and is accepted by DrawString too - but never where a pen is wanted.</summary>
    [Fact]
    public void RewriteForView_BrushLocal_FillsButIsNoPen()
    {
        var result = RewritePaint("""
            var br = new SolidBrush(Color.Red);
            e.Graphics.FillEllipse(br, 1, 2, 3, 4);
            e.Graphics.DrawLine(br, 1, 2, 3, 4);
            """);

        Assert.Equal(
            [
                "var br = new SolidColorBrush(Color.Parse(\"#FFFF0000\"));",
                "e.Context.DrawEllipse(br, null, new Rect(1, 2, 3, 4));",
            ],
            result.MigratedStatements);
    }

    /// <summary>
    /// What Avalonia's pen cannot say stops the handler: GDI+ caps each end separately and has
    /// arrow anchors, and a custom dash pattern is an array this does not read.
    /// </summary>
    [Theory]
    [InlineData("p.EndCap = LineCap.ArrowAnchor;")]
    [InlineData("p.DashStyle = DashStyle.Custom;")]
    [InlineData("p.DashPattern = new float[] { 2, 1 };")]
    public void RewriteForView_PenMemberAvaloniaCannotSay_IsNotMigrated(string statement)
    {
        // A draw call between, or the declaration would be trimmed as a local nothing translated uses.
        var result = RewritePaint("var p = new Pen(Color.Black);\ne.Graphics.DrawLine(p, 1, 2, 3, 4);\n" + statement);

        Assert.Equal(2, result.MigratedStatements.Count);
        Assert.StartsWith(statement, result.RemainingBody.Trim());
    }

    /// <summary>
    /// A system colour has no named Avalonia brush at all, so resolving both palettes through the
    /// one colour pipeline is what keeps <c>Brushes.Control</c> from becoming a name that does not
    /// exist on the other side.
    /// </summary>
    [Fact]
    public void RewriteForView_SystemColourBrush_BecomesExplicitArgb()
    {
        var result = RewritePaint("e.Graphics.FillRectangle(SystemBrushes.Control, 0, 0, 1, 1);");

        var statement = Assert.Single(result.MigratedStatements);
        Assert.Contains("Color.Parse(\"#FF", statement, StringComparison.Ordinal);
        Assert.DoesNotContain("Brushes.Control", statement, StringComparison.Ordinal);
    }

    /// <summary>
    /// DrawString needs a font, and a WinForms Font is one object where Avalonia wants two values.
    /// The Form's own font reads back off the four properties this converter splits a Font into
    /// everywhere else - and the View is a Window or a UserControl, both TemplatedControls, which
    /// is where those four actually live.
    /// </summary>
    [Fact]
    public void RewriteForView_DrawStringWithTheFormsFont_UsesTheViewsOwnTypeface()
    {
        var result = RewritePaint("e.Graphics.DrawString(\"x\", this.Font, Brushes.Black, 1, 2);");

        Assert.Equal(
            [
                "e.Context.DrawText(\n"
                + "    new FormattedText(\n"
                + "        \"x\", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, "
                + "new Typeface(FontFamily, FontStyle, FontWeight), FontSize, "
                + "new SolidColorBrush(Color.Parse(\"#FF000000\"))),\n"
                + "    new Point(1, 2));",
            ],
            result.MigratedStatements);
        Assert.Contains("System.Globalization", result.RequiredUsings);
    }

    /// <summary>
    /// A literal font goes through the same evaluator and formatters the designer path uses, so
    /// the point-to-pixel conversion is the one already written down - 12pt is 16px, not 12.
    /// </summary>
    [Fact]
    public void RewriteForView_DrawStringWithALiteralFont_ConvertsPointsToPixels()
    {
        var result = RewritePaint(
            "e.Graphics.DrawString(\"x\", new Font(\"Arial\", 12f, FontStyle.Bold), Brushes.Black, 1, 2);");

        var statement = Assert.Single(result.MigratedStatements);
        Assert.Contains("new Typeface(\"Arial\", FontStyle.Normal, FontWeight.Bold), 16,", statement, StringComparison.Ordinal);
    }

    /// <summary>
    /// Underline and Strikeout are not slant or weight in Avalonia but a TextDecorations
    /// collection, which a Typeface cannot express - so the statement refuses rather than
    /// silently dropping the decoration.
    /// </summary>
    [Fact]
    public void RewriteForView_DrawStringWithAnUnderlinedFont_IsNotMigrated()
    {
        var result = RewritePaint(
            "e.Graphics.DrawString(\"x\", new Font(\"Arial\", 12f, FontStyle.Underline), Brushes.Black, 1, 2);");

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A control's font is only readable where that element really carries all four properties.
    /// The paint surface itself does not: it derives from Control, which has none of them.
    /// </summary>
    [Fact]
    public void RewriteForView_DrawStringWithAFontFromAnElementThatHasNone_IsNotMigrated()
    {
        var result = RewritePaint("e.Graphics.DrawString(\"x\", this.canvasPanel.Font, Brushes.Black, 1, 2);");

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A point placement is the origin Avalonia's DrawText already wants, so it is the same call
    /// with the coordinates read out of the construction.
    /// </summary>
    [Theory]
    [InlineData("new PointF(1, 2)")]
    [InlineData("new Point(1, 2)")]
    public void RewriteForView_DrawStringAtAPoint_UsesItAsTheOrigin(string point)
    {
        var result = RewritePaint($"e.Graphics.DrawString(\"x\", this.Font, Brushes.Black, {point});");

        var statement = Assert.Single(result.MigratedStatements);
        Assert.EndsWith("    new Point(1, 2));", statement, StringComparison.Ordinal);
        Assert.DoesNotContain("MaxTextWidth", statement, StringComparison.Ordinal);
    }

    /// <summary>
    /// A layout rectangle is an origin *and* a box, and the box is not decoration: it is what made
    /// the text wrap. MaxTextWidth/MaxTextHeight are the same instruction.
    /// </summary>
    [Fact]
    public void RewriteForView_DrawStringInARectangle_BoundsTheText()
    {
        var result = RewritePaint(
            "e.Graphics.DrawString(\"x\", this.Font, Brushes.Black, new RectangleF(1, 2, 30, 40));");

        var statement = Assert.Single(result.MigratedStatements);
        Assert.Contains("        MaxTextWidth = 30,\n        MaxTextHeight = 40,\n", statement, StringComparison.Ordinal);
        Assert.EndsWith("    new Point(1, 2));", statement, StringComparison.Ordinal);
    }

    /// <summary>
    /// The surface's own clip rectangle is already an Avalonia Rect, so its members are read
    /// straight off it rather than reconstructed.
    /// </summary>
    [Fact]
    public void RewriteForView_DrawStringInTheClipRectangle_ReadsItsMembers()
    {
        var result = RewritePaint(
            "e.Graphics.DrawString(\"x\", this.Font, Brushes.Black, e.ClipRectangle);");

        var statement = Assert.Single(result.MigratedStatements);
        Assert.Contains("MaxTextWidth = e.ClipRectangle.Width,", statement, StringComparison.Ordinal);
        Assert.EndsWith("    new Point(e.ClipRectangle.X, e.ClipRectangle.Y));", statement, StringComparison.Ordinal);
    }

    /// <summary>Alignment and trimming both describe behaviour inside a box, and there is one.</summary>
    [Fact]
    public void RewriteForView_DrawStringWithAFormatInARectangle_CarriesTheAlignment()
    {
        var result = RewritePaint(
            "e.Graphics.DrawString(\"x\", this.Font, Brushes.Black, new RectangleF(1, 2, 30, 40), "
            + "new StringFormat { Alignment = StringAlignment.Far, Trimming = StringTrimming.EllipsisWord });");

        var statement = Assert.Single(result.MigratedStatements);
        Assert.Contains("TextAlignment = TextAlignment.Right,", statement, StringComparison.Ordinal);
        Assert.Contains("Trimming = TextTrimming.WordEllipsis,", statement, StringComparison.Ordinal);
    }

    /// <summary>
    /// Without a box there is nothing to align or trim against, and Avalonia applies neither -
    /// so the setting would be emitted and silently do nothing. Refusing is the honest answer.
    /// </summary>
    [Theory]
    [InlineData("1, 2, new StringFormat { Alignment = StringAlignment.Center }")]
    [InlineData("new PointF(1, 2), new StringFormat { Alignment = StringAlignment.Center }")]
    public void RewriteForView_DrawStringWithAFormatButNoBox_IsNotMigrated(string tail)
    {
        var result = RewritePaint($"e.Graphics.DrawString(\"x\", this.Font, Brushes.Black, {tail});");

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// The parts of a StringFormat with no counterpart: vertical placement, which a FormattedText
    /// does not do at all; a trimming mode that cuts without an ellipsis, which Avalonia has none
    /// of; and an opaque static, which a converted body cannot read.
    /// </summary>
    [Theory]
    [InlineData("new StringFormat { LineAlignment = StringAlignment.Center }")]
    [InlineData("new StringFormat { Trimming = StringTrimming.Character }")]
    [InlineData("StringFormat.GenericTypographic")]
    public void RewriteForView_DrawStringWithAnUntranslatableFormat_IsNotMigrated(string format)
    {
        var result = RewritePaint(
            $"e.Graphics.DrawString(\"x\", this.Font, Brushes.Black, new RectangleF(1, 2, 30, 40), {format});");

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A point or rectangle has to be constructed in the call: a local of type PointF could not
    /// survive the conversion at all, since System.Drawing is not there to declare it.
    /// </summary>
    [Fact]
    public void RewriteForView_DrawStringAtAnUnconstructedPoint_IsNotMigrated()
    {
        var result = RewritePaint("e.Graphics.DrawString(\"x\", this.Font, Brushes.Black, somePoint);");

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>An overload with a different arity is a different call, and is refused.</summary>
    [Fact]
    public void RewriteForView_GraphicsOverloadWithAnotherArity_IsNotMigrated()
    {
        var result = RewritePaint("e.Graphics.DrawEllipse(Pens.Black, someRectangle);");

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// Outside a Paint handler <c>e.Graphics</c> resolves to nothing, so the shape is not
    /// recognised at all - which is what keeps this bounded to the one surface that has a context.
    /// </summary>
    [Fact]
    public void RewriteForView_GraphicsCallOutsideAPaintHandler_IsNotMigrated()
    {
        var result = Rewriter.RewriteForView(
            "e.Graphics.DrawEllipse(Pens.Black, 1, 2, 3, 4);",
            FormWith(("canvasPanel", "Panel")),
            signature: new HandlerSignature("e", "PointerPressedEventArgs", ["canvasPanel"]));

        Assert.Empty(result.MigratedStatements);
    }

    // ---- BindingSource rows and Details-ListView rows -------------------------------------
    //
    // These two shapes are the only place this rewriter reads an object initializer or an array,
    // and the tests below are deliberately lopsided: one accepts, the rest refuse. That ratio is
    // the point. `TryRewriteExpression` gained no case for `new`, so the vocabulary grew by
    // exactly two whole shapes, each gated on a plan record that only exists because a designer
    // fact created it.

    /// <summary>A form with a grid bound to a BindingSource, and the plan the planner would make.</summary>
    private static (FormModel Form, DataSourceBindingPlan[] Plans) BoundGrid(
        params string[] rowProperties)
    {
        var form = FormWith(("dataGridView1", "DataGridView"), ("bindingSource1", "BindingSource"));
        form.Controls["dataGridView1"].Properties["DataSource"] =
            new PropertyValue.ControlReference("bindingSource1");

        return (form,
        [
            new DataSourceBindingPlan(
                "dataGridView1", "bindingSource1", "DataGridView1Items",
                "GalleryRow", "Demo.Models", rowProperties),
        ]);
    }

    private const string PopulateBody =
        "this.bindingSource1.DataSource = new BindingList<GalleryRow>\n"
        + "{\n"
        + "    new GalleryRow { Name = \"First\", Active = true },\n"
        + "    new GalleryRow { Name = \"Second\", Active = false },\n"
        + "};";

    [Fact]
    public void RewriteForView_BindingSourcePopulation_FillsTheViewModelCollection()
    {
        var (form, plans) = BoundGrid("Name", "Active");

        var result = Rewriter.RewriteForView(PopulateBody, form, dataSourceBindings: plans);

        Assert.Equal(
            [
                "w2aViewModel.DataGridView1Items.Clear();\n"
                + "w2aViewModel.DataGridView1Items.Add(new GalleryRow { Name = \"First\", Active = true });\n"
                + "w2aViewModel.DataGridView1Items.Add(new GalleryRow { Name = \"Second\", Active = false });",
            ],
            result.MigratedStatements);

        // The row type lives in the generated Models/ folder, which the View has no other reason
        // to reference.
        Assert.Contains("Demo.Models", result.RequiredUsings);
    }

    /// <summary>
    /// Without a plan there is no collection to fill and no proof the type came across, so the
    /// shape is not recognised at all. This is the pre-feature behaviour, and it has to stay: it
    /// is what a DataSource assigned to something that is not a designer BindingSource still does.
    /// </summary>
    [Fact]
    public void RewriteForView_BindingSourcePopulationWithNoPlan_IsNotMigrated()
    {
        var (form, _) = BoundGrid();

        var result = Rewriter.RewriteForView(PopulateBody, form);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>An initializer naming something the carried-over type does not have.</summary>
    [Fact]
    public void RewriteForView_BindingSourceRowWithAnUnknownProperty_IsNotMigrated()
    {
        var (form, plans) = BoundGrid("Name");

        var result = Rewriter.RewriteForView(PopulateBody, form, dataSourceBindings: plans);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// The plan settled the element type before any body ran. A body naming a different one is
    /// refused rather than emitted - the collection is declared with the plan's type, so the two
    /// disagreeing would be a CS0029 in the generated project and nowhere else.
    /// </summary>
    [Fact]
    public void RewriteForView_BindingSourceRowOfADifferentType_IsNotMigrated()
    {
        var (form, plans) = BoundGrid("Name", "Active");

        var result = Rewriter.RewriteForView(
            PopulateBody.Replace("BindingList<GalleryRow>", "BindingList<OtherRow>"),
            form,
            dataSourceBindings: plans);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// A HashSet reorders and drops duplicates, so copying it element by element into an ordered
    /// collection is not the same program. Only the ordered wrappers are on the whitelist.
    /// </summary>
    [Fact]
    public void RewriteForView_BindingSourceFromAnUnorderedCollection_IsNotMigrated()
    {
        var (form, plans) = BoundGrid("Name", "Active");

        var result = Rewriter.RewriteForView(
            PopulateBody.Replace("BindingList<GalleryRow>", "HashSet<GalleryRow>"),
            form,
            dataSourceBindings: plans);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>A row built through a constructor says nothing about which property got which value.</summary>
    [Fact]
    public void RewriteForView_BindingSourceRowWithConstructorArguments_IsNotMigrated()
    {
        var (form, plans) = BoundGrid("Name", "Active");

        var result = Rewriter.RewriteForView(
            "this.bindingSource1.DataSource = new BindingList<GalleryRow> { new GalleryRow(\"First\") };",
            form,
            dataSourceBindings: plans);

        Assert.Empty(result.MigratedStatements);
    }

    /// <summary>
    /// The bound that matters most: an initializer is read *only* as the right-hand side of a
    /// DataSource assignment. Anywhere else it is still an unknown expression, which is what keeps
    /// this from being "the rewriter learned object initializers".
    /// </summary>
    [Fact]
    public void RewriteForView_ObjectInitializerAnywhereElse_IsNotMigrated()
    {
        var (form, plans) = BoundGrid("Name", "Active");

        var declared = Rewriter.RewriteForView(
            "var rows = new BindingList<GalleryRow> { new GalleryRow { Name = \"First\" } };",
            form,
            dataSourceBindings: plans);

        Assert.Empty(declared.MigratedStatements);

        var assigned = Rewriter.RewriteForView(
            "this.dataGridView1.Tag = new GalleryRow { Name = \"First\" };",
            form,
            dataSourceBindings: plans);

        Assert.Empty(assigned.MigratedStatements);
    }

    /// <summary>A Details ListView with columns: the row is the sub-item texts, in column order.</summary>
    [Fact]
    public void RewriteForView_DetailsListViewItem_BecomesAViewModelRow()
    {
        var form = DetailsListView("nameColumn", "sizeColumn");
        ListViewRowsPlan[] plans =
            [new("itemsListView", "ItemsListViewRows", ["nameColumn", "sizeColumn"])];

        var result = Rewriter.RewriteForView(
            "this.itemsListView.Items.Add(new ListViewItem(new[] { \"readme.txt\", \"2 KB\" }));",
            form,
            listViewRows: plans);

        Assert.Equal(
            ["w2aViewModel.ItemsListViewRows.Add(new[] { \"readme.txt\", \"2 KB\" });"],
            result.MigratedStatements);
    }

    /// <summary>The one-string form is the whole row on a one-column grid.</summary>
    [Fact]
    public void RewriteForView_SingleColumnDetailsListViewItem_BecomesAViewModelRow()
    {
        var form = DetailsListView("nameColumn");
        ListViewRowsPlan[] plans = [new("itemsListView", "ItemsListViewRows", ["nameColumn"])];

        var result = Rewriter.RewriteForView(
            "this.itemsListView.Items.Add(new ListViewItem(\"readme.txt\"));", form, listViewRows: plans);

        Assert.Equal(
            ["w2aViewModel.ItemsListViewRows.Add(new[] { \"readme.txt\" });"],
            result.MigratedStatements);
    }

    /// <summary>
    /// Fewer cells than columns is refused rather than padded. Guessing what belongs in the
    /// missing column is exactly the kind of invention this converter does not do.
    /// </summary>
    [Fact]
    public void RewriteForView_DetailsListViewItemWithTheWrongCellCount_IsNotMigrated()
    {
        var form = DetailsListView("nameColumn", "sizeColumn");
        ListViewRowsPlan[] plans =
            [new("itemsListView", "ItemsListViewRows", ["nameColumn", "sizeColumn"])];

        var result = Rewriter.RewriteForView(
            "this.itemsListView.Items.Add(new ListViewItem(new[] { \"readme.txt\" }));",
            form,
            listViewRows: plans);

        Assert.Empty(result.MigratedStatements);
    }

    private static FormModel DetailsListView(params string[] columnFieldNames)
    {
        var form = FormWith(("itemsListView", "ListView"));
        var listView = form.Controls["itemsListView"];
        listView.Properties["View"] = new PropertyValue.EnumMembers(["Details"]);

        foreach (var columnFieldName in columnFieldNames)
        {
            var column = new ControlModel { FieldName = columnFieldName, ClrTypeName = "ColumnHeader" };
            form.Controls[columnFieldName] = column;
            listView.Children.Add(column);
        }

        return form;
    }

    private static FormModel FormWith(params (string FieldName, string TypeName)[] controls)
    {
        var formModel = new FormModel { ClassName = "Form1" };
        foreach (var (fieldName, typeName) in controls)
        {
            var control = new ControlModel { FieldName = fieldName, ClrTypeName = typeName };
            formModel.Controls[fieldName] = control;
            formModel.RootControls.Add(control);
        }

        return formModel;
    }
}

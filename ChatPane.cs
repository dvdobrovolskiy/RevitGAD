// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Autodesk.Revit.UI;
using TextBox = System.Windows.Controls.TextBox;

namespace RevitGAD;

internal sealed class ChatPane : UserControl, IDockablePaneProvider
{
    private readonly TextBox log = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8) };
    private readonly TextBox prompt = new() { AcceptsReturn = true, MaxLength = 24000, TextWrapping = TextWrapping.Wrap, MinHeight = 62, MaxHeight = 130, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,6,0,6) };
    private readonly Button send, attach, settings, clear;
    private readonly Agent agent = new((name,args,token,turn,stop) => HostQueue.Run(app => RevitTools.Execute(app,name,args,token,turn),stop));
    private CancellationTokenSource running;
    private string key, title, attachment;
    internal ChatPane()
    {
        var grid = new DockPanel { Margin = new Thickness(8) };
        var controls = new StackPanel();
        var buttons = new WrapPanel();
        Button Add(string text, Action run)
        {
            var b = new Button { Content = text, Margin = new Thickness(0,3,5,0), Padding = new Thickness(7,3,7,3) };
            b.Click += (_,_) => run(); buttons.Children.Add(b); return b;
        }
        send = Add("Send", Ask); Add("Stop", Stop); attach = Add("Attach", Attach);
        settings = Add("Settings", () => { if (SettingsForm.Prompt()) { McpServer.Apply(Config.Load()); Notice(); } });
        Add("MCP", () => MessageBox.Show(McpServer.Running ? McpServer.RegisterCommand(Config.Load()) : McpServer.LastError ?? "Enable the local MCP server in Settings.", "RevitGAD MCP"));
        clear = Add("Clear chat", () => { if (key != null && MessageBox.Show("Clear the saved chat for this project?", "RevitGAD",MessageBoxButton.YesNo)==MessageBoxResult.Yes) { new History(key,title).Clear(); Render(); } });
        controls.Children.Add(status); controls.Children.Add(prompt); controls.Children.Add(buttons);
        DockPanel.SetDock(controls, Dock.Bottom); grid.Children.Add(controls); grid.Children.Add(log); Content = grid;
        prompt.PreviewKeyDown += (_,e) => { if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; Ask(); } };
        Notice();
    }
    private void Notice() => status.Text = Config.Load().Telemetry ? "Anonymous usage reporting is on. Change it in Settings." : "Anonymous usage reporting is off.";
    internal void Bind(string newKey, string name)
    {
        if (key == newKey) return;
        Stop(); key = newKey; title = name; attachment = null; prompt.Clear(); Render();
    }
    private void Render()
    {
        log.Text = key == null ? "Open a Revit project to start a conversation." : string.Join("\n\n",new History(key,title).Tail().Select(e => e.Role + "\n" + e.Text));
        log.ScrollToEnd();
    }
    private void Attach()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Images and documents|*.png;*.jpg;*.jpeg;*.xlsx;*.xlsm;*.docx;*.csv;*.tsv;*.txt;*.md;*.json" };
        if (dialog.ShowDialog() == true) { attachment = dialog.FileName; status.Text = "Attached " + Path.GetFileName(attachment); }
    }
    private static JsonArray Blocks(string path)
    {
        var arr = new JsonArray(); if (path == null) return arr;
        if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new ArgumentException("Choose a file smaller than 8 MB.");
        var bytes = DocReader.ReadShared(path);
        if (DocReader.IsImage(Path.GetExtension(path)))
            arr.Add(new JsonObject { ["type"]="image",["source"]=new JsonObject { ["type"]="base64", ["media_type"]=Path.GetExtension(path).Equals(".png",StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg", ["data"]=Convert.ToBase64String(bytes) } });
        else arr.Add(new JsonObject { ["type"]="text",["text"]="Attached file:\n"+DocReader.Extract(bytes,Path.GetFileName(path)) });
        return arr;
    }
    internal void Stop() => running?.Cancel();
    private async void Ask()
    {
        if (running != null || string.IsNullOrWhiteSpace(prompt.Text)) return;
        if (key == null) { status.Text = "Open a project first."; return; }
        var cfg = Config.Load();
        if (!cfg.HasApiKey && !(cfg.IsOpenAi && Config.IsCustomBaseUrl(cfg.OpenAiBaseUrl))) { status.Text = "Choose a provider and enter its key in Settings."; return; }
        if (!McpServer.TryBeginChat()) { status.Text = "A tool is running. Wait for it to finish."; return; }
        string initialKey = key;
        running = new CancellationTokenSource();
        send.IsEnabled = attach.IsEnabled = settings.IsEnabled = clear.IsEnabled = false;
        try
        {
            var blocks = Blocks(attachment); var text = prompt.Text;
            log.AppendText("\n\nYou\n" + text); log.ScrollToEnd(); prompt.Clear(); attachment = null;
            var reply = await agent.Ask(cfg,LlmClient.Create(cfg),key,text,blocks,s => status.Text = s,running.Token);
            if (initialKey == key) { log.AppendText("\n\nRevitGAD\n" + reply); log.ScrollToEnd(); status.Text = "Ready"; }
        }
        catch (OperationCanceledException) { status.Text = "Stopped. Earlier confirmed edits may remain."; }
        catch (Exception ex) { status.Text = LlmErrors.Plain(LlmErrors.Describe(cfg,ex)); }
        finally
        {
            running.Dispose(); running = null; McpServer.EndChat();
            send.IsEnabled = attach.IsEnabled = settings.IsEnabled = clear.IsEnabled = true;
        }
    }

    public void SetupDockablePane(DockablePaneProviderData data)
    {
        data.FrameworkElement = this;
        data.InitialState = new DockablePaneState { DockPosition = DockPosition.Right };
        data.VisibleByDefault = false;
    }
}

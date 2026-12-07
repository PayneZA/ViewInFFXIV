using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using ViewInFFXIV.Host;
using ViewInFFXIV.Shared;

namespace ViewInFFXIV.Windows;

/// <summary>The Watch tab while a video link is on the TV, and the link box used to put it there.</summary>
public sealed partial class MainWindow
{
    private string linkInput = "";
    private string? relayInput;

    private LinkVideo Link => plugin.Link;

    /// <summary>The picture, the page's title, play/pause and seeking, pop out/in, your volume, and the way back.</summary>
    private void DrawLink()
    {
        var status = Link.Status;
        DrawLinkOffer();
        var avail = ImGui.GetContentRegionAvail().X;
        DrawPicture(avail);
        if (Link.Starting)
        {
            ImGui.Spacing();
            Ui.Centered((status.Activity.Length > 0 ? status.Activity : "Opening the page") + "…", Ui.TextDim);
        }
        else
        {
            using (titleFont.Push())
                ImGui.TextUnformatted(Ui.Fit(Link.DisplayTitle, avail));
            var meta = new List<string>();
            if (status.Site.Length > 0)
                meta.Add(status.Site);
            if (status.Picture && status.Live)
                meta.Add("live");
            if (status.Picture && status.VideoHeight > 0)
                meta.Add($"{status.VideoHeight}p");
            meta.Add(Link.Sharing ? "on everyone's TV" : Link.Following ? $"with {Link.SharedBy}" : "just you");
            Ui.Dim(Ui.Fit(string.Join("  ·  ", meta), avail));

            // How keeping in step is going, when it isn't simply in step.
            if (Link.Following && !Link.Sync.InSync && Link.Sync.Note.Length > 0)
                Ui.Dim(Ui.Fit(Link.Sync.Note, avail));
            else if (Link.Sharing && status.Shown)
                Ui.Dim("Popped out: friends hold where they are until you pop back in.");
        }

        if (status.Stuck)
            Warn("Nothing is playing yet. The site may want a click first, like an age check or its play button: pop out, start the video on the page, then pop back in.");
        if (status.Protected)
            Warn("This video is copy-protected, so the TV can only show black.");

        ImGui.Spacing();
        if (Link.CanSeek)
            controls.DrawLinkSeek(status, avail);
        DrawLinkButtons(plugin, controls, 1f);

        if (Link.CanShare && !Link.Sharing && !Link.Following && !Link.Starting)
        {
            ImGui.Spacing();
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Users, "Watch together"))
                Link.Share();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Put this video on everyone's TV in the party (friends with Matinee), kept in step");
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextUnformatted("Another link");
        DrawLinkPicker(ImGui.GetContentRegionAvail().X, Link.CanShare);

        static void Warn(string text)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Ui.Warn);
            ImGui.TextWrapped(text);
            ImGui.PopStyleColor();
        }
    }

    /// <summary>Back/play/forward, pop out/in, your volume, and stop (or back to the party). Shared with the mini remote.</summary>
    internal static void DrawLinkButtons(Plugin plugin, PlayerControls controls, float scale)
    {
        var link = plugin.Link;
        var status = link.Status;
        var small = 34f * scale;
        var big = 44f * scale;
        var y = ImGui.GetCursorPosY();
        var middle = y + ((big - small) / 2);
        var seek = link.CanSeek;

        if (seek)
        {
            ImGui.SetCursorPosY(middle);
            if (Ui.RoundIconButton("##lback", FontAwesomeIcon.UndoAlt, small, tooltip: "Back 10 s"))
                link.Control(PlaybackCommands.Skip(-10));
            ImGui.SameLine();
        }

        // Send what the button shows, not a toggle.
        ImGui.SetCursorPosY(y);
        var paused = !status.Playing;
        if (Ui.RoundIconButton("##lplay", paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, big, accent: true, tooltip: paused ? "Play" : "Pause", enabled: !link.Starting))
            link.Control(paused ? "play" : "pause");

        if (seek)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosY(middle);
            if (Ui.RoundIconButton("##lfwd", FontAwesomeIcon.RedoAlt, small, tooltip: "Forward 10 s"))
                link.Control(PlaybackCommands.Skip(10));
        }

        ImGui.SameLine();
        ImGui.SetCursorPosY(middle);
        var shown = status.Shown;
        if (Ui.RoundIconButton("##lpop", shown ? FontAwesomeIcon.CompressAlt : FontAwesomeIcon.ExternalLinkAlt, small, accent: shown || status.Stuck,
                tooltip: shown ? "Pop in: back off your screen, only the video on the TV" : "Pop out: show the page on your monitor\n(to start the video, or answer an age check)"))
            link.TogglePop();

        ImGui.SameLine();
        ImGui.SetCursorPosY(middle);
        controls.DrawStreamVolume(small, 80f * scale);

        var party = link.InParty;
        var stopTip = link.Sharing ? "Stop the video for everyone (back to the party)"
            : link.Following ? "Back to the party (just you: the others keep watching)"
            : party ? "Back to the watch party"
            : "Stop the video";
        ImGui.SameLine();
        ImGui.SetCursorPosY(middle);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, ImGui.GetContentRegionAvail().X - small));
        if (Ui.RoundIconButton("##linkstop", party ? FontAwesomeIcon.Users : FontAwesomeIcon.Stop, small, tooltip: stopTip))
            link.Stop();

        ImGui.SetCursorPosY(y + big + ImGui.GetStyle().ItemSpacing.Y);
    }

    /// <summary>
    /// The link box: Watch, or in a party Just me and Watch together (Enter is always just you). Returns true when a
    /// link was put on the TV.
    /// </summary>
    private bool DrawLinkPicker(float width, bool together = false)
    {
        ImGui.SetNextItemWidth(width - (together ? 220 : 80));
        var enter = ImGui.InputTextWithHint("##link", "Paste a link to a video page", ref linkInput, 2048, ImGuiInputTextFlags.EnterReturnsTrue);
        var text = linkInput.Trim();
        var opened = false;
        ImGui.SameLine();
        if ((ImGui.Button(together ? "Just me##link" : "Watch##link", new Vector2(together ? 80 : 72, 0)) || enter) && text.Length > 0)
            opened = Link.Watch(text);
        if (together && ImGui.IsItemHovered())
            ImGui.SetTooltip("On your TV only; the party carries on");

        if (together)
        {
            ImGui.SameLine();
            if (ImGui.Button("Watch together##link", new Vector2(126, 0)) && text.Length > 0)
                opened = Link.Watch(text, together: true);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("On everyone's TV in the party (friends with Matinee), kept in step");
        }

        if (opened)
            linkInput = "";
        return opened;
    }

    /// <summary>A friend shares a video you aren't watching: one click to watch it with them.</summary>
    private void DrawLinkOffer()
    {
        if (!Link.HasOffer)
            return;

        Ui.Card("linkoffer", width =>
        {
            ImGui.TextUnformatted($"{Link.OfferBy} is sharing a video");
            Ui.Dim("Kept in step with theirs. The site may ask you for an age check or a click first: pop out once.");
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Users, "Watch together##offer"))
                Link.JoinShared();
        });
    }

    /// <summary>Under the Twitch card: put the video on any web page on the TV, without a party.</summary>
    private void DrawLinkWelcome()
    {
        Ui.Card("link", width =>
        {
            ImGui.TextUnformatted("A video from any site");
            ImGui.PushStyleColor(ImGuiCol.Text, Ui.TextDim);
            ImGui.TextWrapped("Paste the link of a page with a video on it. Only the video shows on the TV, and only on yours.");
            ImGui.PopStyleColor();
            ImGui.Spacing();
            DrawLinkPicker(width);
        });
    }

    /// <summary>In a party: a button by the search box that opens the link box.</summary>
    private void DrawLinkPopupButton()
    {
        if (ImGuiComponents.IconButton("##linkopen", FontAwesomeIcon.Link))
            ImGui.OpenPopup("linkpick");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(Link.HasOffer ? $"{Link.OfferBy} is sharing a video: watch it with them"
                : "Put a video from any site on your TV, or on everyone's\n(just you: the party carries on, and you come back to it with one click)");

        using var popup = Dalamud.Interface.Utility.Raii.ImRaii.Popup("linkpick");
        if (!popup.Success)
            return;
        if (Link.HasOffer)
        {
            ImGui.TextUnformatted($"{Link.OfferBy} is sharing a video");
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Users, "Watch together##offerpop"))
            {
                Link.JoinShared();
                ImGui.CloseCurrentPopup();
            }

            ImGui.Separator();
        }

        ImGui.TextUnformatted("A video from any site");
        Ui.Dim(Link.CanShare ? "Just you (friends keep watching the party), or on everyone's TV." : "Just for you: friends keep watching the party.");
        if (DrawLinkPicker(Link.CanShare ? 480 : 360, Link.CanShare))
            ImGui.CloseCurrentPopup();
    }
}

using Avalonia.Controls;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>A part of the window's work, such as Content. The frame shows one place at a time and knows nothing of what is in it.</summary>
public interface IPlace
{
    string Title { get; }
    string Icon { get; }
    Control View { get; }

    /// <summary>What the place puts in the sidebar.</summary>
    Control? Side { get; }

    /// <summary>What the place can do now. Read again each time, since it may depend on what is open.</summary>
    IEnumerable<Command> Commands { get; }

    /// <summary>Whether Back goes back inside the place, and not to the place before it.</summary>
    bool CanGoBack { get; }

    /// <summary>What is open here, for the window's title.</summary>
    string? Subject { get; }

    /// <summary>Another environment is open, or none. Whatever was asked of the one before must be dropped.</summary>
    void Enter(IWorkspace? workspace);

    /// <summary>Takes the keyboard's focus, when the place is shown or an overlay closes.</summary>
    void Focus();
}

/// <summary>What the frame does for its places.</summary>
public interface IFrame
{
    Settings Settings { get; }
    Overlays Overlays { get; }

    /// <summary>Shows a place, as a person who chose it. The place before it keeps its state.</summary>
    void Go(IPlace place);

    /// <summary>Goes to an entry or a record in the place where it belongs. Back leads here again.</summary>
    void Follow(Target target, string? title);

    /// <summary>The place's subject or the host's traffic changed.</summary>
    void Update();

    /// <summary>Copies a text and says so in the status line.</summary>
    void Copy(string text, string what);
    void Say(string message);

    /// <summary>Opens a page in the person's browser.</summary>
    void Browse(Uri page);

    /// <summary>The host no longer accepts the sign-in: the frame asks the person to sign in again.</summary>
    void SignedOut(DevToolsException error);

    /// <summary>Asks the person whether to sign in again with admin rights, and does so only when they continue.</summary>
    void SignInWithAdmin();
}

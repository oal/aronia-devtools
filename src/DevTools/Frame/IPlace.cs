using Avalonia.Controls;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>A part of the window's work, such as Content. The frame shows one place at a time and knows nothing of what is in it.</summary>
public interface IPlace
{
    string Title { get; }
    string Icon { get; }
    Control View { get; }

    /// <summary>Whether the place has nothing to show until an environment is open. The frame then covers it with what stands in the way.</summary>
    bool NeedsEnvironment { get; }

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

    /// <summary>Something was written since the place was shown last, so what it has read may be old: it reads again what it shows.</summary>
    void Renew();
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

    /// <summary>Opens an operation with its input filled in. One that only reads, and has all it needs, runs at once. Any other waits for the person. Back leads here again.</summary>
    void Run(OperationCall call);

    /// <summary>
    /// Opens the review of a pull, of fetching files or of an adoption, for a call that asks to do it and not to fill in its form. A pull without a source asks for
    /// one first when there are several. Says why instead when it can't be done now. Back leads here again.
    /// </summary>
    void Sync(OperationCall call);

    /// <summary>Asks for the other environment of a push and then checks it. Says why instead when there can't be one now.</summary>
    /// <param name="here">Whether the open environment is written to. Otherwise the other one is opened first, with the usual question about what would be lost.</param>
    void Push(bool here);

    /// <summary>Checks a file for an upload in the operations, for a field or for a new entry.</summary>
    /// <param name="path">Null lets the person choose it.</param>
    void Upload(string? path = null, FileUse? use = null);

    /// <summary>Opens the form of a new entry with a file that the host has. Back leads here again.</summary>
    void New(TypeInfo type, HostFile file);

    /// <summary>Goes back to where the person came from, when they came here from another place.</summary>
    void Return();

    /// <summary>Lets the person choose a file on this machine. Null when they don't.</summary>
    Task<string?> PickFileAsync();

    /// <summary>Lets the person choose where to save a file. The system asks before a file that is there is replaced. Null when they don't.</summary>
    Task<string?> PickSaveAsync(string name);

    /// <summary>A call was carried out, or may have been. The other places read again when they are shown next.</summary>
    void Written();

    /// <summary>Whether the key that is handled now was down already, and only repeats. A review must not take it for an answer.</summary>
    bool KeyRepeats { get; }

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

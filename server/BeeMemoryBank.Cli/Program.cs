using System.CommandLine;
using System.CommandLine.Builder;
using System.CommandLine.Parsing;
using BeeMemoryBank.Cli.Commands;

// In the full node's container `docker exec` enters as root while the node runs as another user: continue as that user (before anything is opened).
BeeMemoryBank.Cli.ContainerUser.Apply();

// Where the master password comes from on an encrypted folder (docs/design/step-b-spec.md 5.9): read before the parser runs.
BeeMemoryBank.Cli.CliSealed.Capture(args);

var defaultDataPath = Environment.GetEnvironmentVariable("BMB_DATA_PATH")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bmb", "data");

var dataOption = new Option<string>(
    "--data",
    () => defaultDataPath,
    "Path to the data directory (or BMB_DATA_PATH)");
dataOption.AddAlias("-d");

var root = new RootCommand("BeeMemoryBank — personal knowledge base with E2E encryption");
root.AddGlobalOption(dataOption);

// The password of an encrypted folder, for the verbs that read or write the vault in this process (the verbs with their own --password use that).
var sealedPasswordStdinOpt = new Option<bool>("--password-stdin",
    "Read the master password from the first line of stdin (an encrypted folder only; otherwise it is asked for on the terminal)");

// ─── bmb init ───────────────────────────────────────────────────────────────

var initNameOpt = new Option<string>("--name", "Node name") { IsRequired = true };
// The password is not a required argument: --password stays (it is documented) but sits in the process list and the shell
// history, so --password-stdin or the terminal prompt are the way to give it (PasswordInput).
var initPasswordOpt = new Option<string?>("--password",
    "Master password. Visible in the process list and the shell history: prefer --password-stdin, or leave it out to be asked.");
var initPasswordStdinOpt = new Option<bool>("--password-stdin", "Read the master password from the first line of stdin");
var initHintOpt = new Option<string?>("--hint",
    "Password hint (required): shown on the sign-in page if the master password is forgotten. Asked for when left out.");
var initSavedKeyOpt = new Option<bool>("--i-saved-the-key",
    "Confirm that you wrote down the recovery key this command prints. Without it the command asks on the terminal; " +
    "an unattended run with redirected stdin cannot answer, so the node stays gated, the first web sign-in shows a new " +
    "key (a second recovery slot) and asks again.");

var initCmd = new Command("init", "Initial node setup");
initCmd.AddOption(initNameOpt);
initCmd.AddOption(initPasswordOpt);
initCmd.AddOption(initPasswordStdinOpt);
initCmd.AddOption(initHintOpt);
initCmd.AddOption(initSavedKeyOpt);
initCmd.SetHandler(async (data, name, password, passwordStdin, hint, savedKey) =>
{
    var resolved = BeeMemoryBank.Cli.PasswordInput.Resolve(password, passwordStdin, "Master password: ",
        Console.In, Console.IsInputRedirected, Console.Error);
    if (resolved is null) Environment.Exit(1);
    var resolvedHint = BeeMemoryBank.Cli.PasswordHintInput.Resolve(hint, "Password hint: ");
    if (resolvedHint is null) Environment.Exit(1);
    Environment.Exit(await InitCommand.HandleAsync(data, name, resolved!, resolvedHint, savedKey));
}, dataOption, initNameOpt, initPasswordOpt, initPasswordStdinOpt, initHintOpt, initSavedKeyOpt);

// bmb init reset — host-only node wipe. The web UI has the same operation on the superadmin-only
// Admin page; this is the fallback for when nobody can sign in any more.
var resetPasswordOpt = new Option<string>("--master-password", "Master password (confirmation)") { IsRequired = true };
var resetYesOpt = new Option<bool>("--yes", "Confirm the wipe. Without it the command refuses to run.");
var resetCmd = new Command("reset", "Wipe this node back to first-run Setup (DESTRUCTIVE)");
resetCmd.AddOption(resetPasswordOpt);
resetCmd.AddOption(resetYesOpt);
resetCmd.SetHandler(async (data, password, yes) =>
{
    Environment.Exit(await InitCommand.ResetAsync(data, password, yes));
}, dataOption, resetPasswordOpt, resetYesOpt);
initCmd.AddCommand(resetCmd);

root.AddCommand(initCmd);

// ─── bmb join ──────────────────────────────────────────────────────────────

var joinRemoteOpt = new Option<string>("--remote", "Remote node URL (e.g. https://bmb.example.com). Not needed with --code.");
var joinCodeOpt = new Option<string?>("--code",
    "The join code another computer shows under Admin > Connect a device (bmb-join:?a=...). It carries the address, a one-time " +
    "token and the pin of that computer's certificate: the join goes only to the computer it belongs to. Replaces --remote.");
var joinPasswordOpt = new Option<string?>("--password",
    "Network master password. Visible in the process list and the shell history: prefer --password-stdin, or leave it out to be asked.");
var joinPasswordStdinOpt = new Option<bool>("--password-stdin", "Read the network master password from the first line of stdin");
var joinNameOpt = new Option<string>("--name", "Name of this node") { IsRequired = true };
var joinAllowInsecureOpt = new Option<bool>("--allow-insecure-http",
    "Allow joining over plain HTTP to non-loopback hosts. Off by default — plain HTTP " +
    "lets a network attacker MITM the join and inject peer pubkeys. Use only on trusted LAN.");
var joinHintOpt = new Option<string?>("--hint",
    "Password hint (required): shown on the sign-in page if the master password is forgotten. Asked for when left out.");
var joinSavedKeyOpt = new Option<bool>("--i-saved-the-key",
    "Confirm that you wrote down the recovery key this command prints. Without it the command asks on the terminal; " +
    "an unattended run with redirected stdin cannot answer, so the node stays gated, the first web sign-in shows a new " +
    "key (a second recovery slot) and asks again.");
var joinLoginOpt = new Option<string?>("--login",
    "Username on the remote node whose password you are entering (used when multiple superadmins share the same password).");
var joinSharedOpt = new Option<bool>("--shared",
    "Register this node as a shared server of the organisation instead of a personal device.");

var joinCmd = new Command("join", "Join a node to an existing BeeMemoryBank network");
joinCmd.AddOption(joinRemoteOpt);
joinCmd.AddOption(joinCodeOpt);
joinCmd.AddOption(joinPasswordOpt);
joinCmd.AddOption(joinPasswordStdinOpt);
joinCmd.AddOption(joinNameOpt);
joinCmd.AddOption(joinAllowInsecureOpt);
joinCmd.AddOption(joinHintOpt);
joinCmd.AddOption(joinSavedKeyOpt);
joinCmd.AddOption(joinLoginOpt);
joinCmd.AddOption(joinSharedOpt);
// One InvocationContext instead of nine handler parameters: this beta of System.CommandLine has no overload that wide.
joinCmd.SetHandler(async (System.CommandLine.Invocation.InvocationContext context) =>
{
    var parsed = context.ParseResult;
    var data = parsed.GetValueForOption(dataOption);
    var resolved = BeeMemoryBank.Cli.PasswordInput.Resolve(parsed.GetValueForOption(joinPasswordOpt),
        parsed.GetValueForOption(joinPasswordStdinOpt), "Network master password: ",
        Console.In, Console.IsInputRedirected, Console.Error);
    if (resolved is null) Environment.Exit(1);
    var resolvedHint = BeeMemoryBank.Cli.PasswordHintInput.Resolve(parsed.GetValueForOption(joinHintOpt), "Password hint: ");
    if (resolvedHint is null) Environment.Exit(1);
    Environment.Exit(await JoinCommand.HandleAsync(data, parsed.GetValueForOption(joinRemoteOpt) ?? "", resolved!,
        parsed.GetValueForOption(joinNameOpt), parsed.GetValueForOption(joinAllowInsecureOpt),
        joinCode: parsed.GetValueForOption(joinCodeOpt), passwordHint: resolvedHint,
        iSavedTheKey: parsed.GetValueForOption(joinSavedKeyOpt),
        login: parsed.GetValueForOption(joinLoginOpt),
        shared: parsed.GetValueForOption(joinSharedOpt)));
});
root.AddCommand(joinCmd);

// ─── bmb status ─────────────────────────────────────────────────────────────

var statusCmd = new Command("status", "Node status: name, article count");
statusCmd.SetHandler(async (data) =>
{
    Environment.Exit(await StatusCommand.HandleAsync(data));
}, dataOption);
root.AddCommand(statusCmd);

// ─── bmb unlock ─────────────────────────────────────────────────────────────

var unlockPasswordOpt = new Option<string>("--password", "Master password") { IsRequired = true };

var unlockCmd = new Command("unlock", "Verify password (unlock master key)");
unlockCmd.AddOption(unlockPasswordOpt);
unlockCmd.SetHandler(async (data, password) =>
{
    Environment.Exit(await UnlockCommand.HandleAsync(data, password));
}, dataOption, unlockPasswordOpt);
root.AddCommand(unlockCmd);

// ─── bmb article ────────────────────────────────────────────────────────────

var articleCmd = new Command("article", "Article management");

// bmb article list
var listPathOpt = new Option<string?>("--path", "Filter by tree path (e.g. /Work)");
var listCmd = new Command("list", "List articles");
listCmd.AddOption(listPathOpt);
listCmd.AddOption(sealedPasswordStdinOpt);
listCmd.SetHandler(async (data, path) =>
{
    Environment.Exit(await ArticleCommand.HandleListAsync(data, path));
}, dataOption, listPathOpt);
articleCmd.AddCommand(listCmd);

// bmb article get <id>
var getIdArg = new Argument<Guid>("id", "Article ID");
var getContentOpt = new Option<bool>("--content", "Show content (requires --password)");
var getPasswordOpt = new Option<string?>("--password", "Master password (for content decryption)");
var getCmd = new Command("get", "Article metadata (with --content — decrypt body)");
getCmd.AddArgument(getIdArg);
getCmd.AddOption(getContentOpt);
getCmd.AddOption(getPasswordOpt);
getCmd.AddOption(sealedPasswordStdinOpt);
getCmd.SetHandler(async (data, id, showContent, password) =>
{
    Environment.Exit(await ArticleCommand.HandleGetAsync(data, id, showContent, password));
}, dataOption, getIdArg, getContentOpt, getPasswordOpt);
articleCmd.AddCommand(getCmd);

// bmb article create
var createTitleOpt = new Option<string>("--title", "Title") { IsRequired = true };
var createPathOpt = new Option<string>("--path", "Tree path (e.g. /Work/Dev)") { IsRequired = true };
var createContentOpt = new Option<string>("--content", "Article content") { IsRequired = true };
var createPasswordOpt = new Option<string>("--password", "Master password") { IsRequired = true };
var createCmd = new Command("create", "Create an article");
createCmd.AddOption(createTitleOpt);
createCmd.AddOption(createPathOpt);
createCmd.AddOption(createContentOpt);
createCmd.AddOption(createPasswordOpt);
createCmd.SetHandler(async (data, title, path, content, password) =>
{
    Environment.Exit(await ArticleCommand.HandleCreateAsync(data, title, path, content, password));
}, dataOption, createTitleOpt, createPathOpt, createContentOpt, createPasswordOpt);
articleCmd.AddCommand(createCmd);

// bmb article delete <id>
var deleteIdArg = new Argument<Guid>("id", "Article ID");
var deletePasswordOpt = new Option<string>("--password", "Master password (required to sign delete event)") { IsRequired = true };
var deleteCmd = new Command("delete", "Delete an article (soft delete)");
deleteCmd.AddArgument(deleteIdArg);
deleteCmd.AddOption(deletePasswordOpt);
deleteCmd.SetHandler(async (data, id, password) =>
{
    Environment.Exit(await ArticleCommand.HandleDeleteAsync(data, id, password));
}, dataOption, deleteIdArg, deletePasswordOpt);
articleCmd.AddCommand(deleteCmd);

root.AddCommand(articleCmd);

// ─── bmb agent ──────────────────────────────────────────────────────────────

var agentCmd = new Command("agent", "Agent management");

// bmb agent create
var agentNameOpt = new Option<string>("--name", "Agent name") { IsRequired = true };
var agentDescOpt = new Option<string?>("--description", "Optional description");
var agentOwnerOpt = new Option<int>("--owner-id", () => 0, "Owner user id (defaults to first active user)");
var agentPasswordOpt = new Option<string>("--password", "Master password") { IsRequired = true };

var agentCreateCmd = new Command("create", "Create an agent and print its API key");
agentCreateCmd.AddOption(agentNameOpt);
agentCreateCmd.AddOption(agentDescOpt);
agentCreateCmd.AddOption(agentOwnerOpt);
agentCreateCmd.AddOption(agentPasswordOpt);
agentCreateCmd.SetHandler(async (data, name, desc, ownerId, password) =>
{
    Environment.Exit(await AgentCommand.HandleCreateAsync(data, name, desc, ownerId, password));
}, dataOption, agentNameOpt, agentDescOpt, agentOwnerOpt, agentPasswordOpt);
agentCmd.AddCommand(agentCreateCmd);

root.AddCommand(agentCmd);

// ─── bmb snapshot ───────────────────────────────────────────────────────────

var snapshotCmd = new Command("snapshot", "Snapshot management (Phase 6)");

var snapshotCreateCmd = new Command("create", "Create a snapshot");
snapshotCreateCmd.AddOption(sealedPasswordStdinOpt);
snapshotCreateCmd.SetHandler(async (data) =>
{
    Environment.Exit(await SnapshotCommand.HandleCreateAsync(data));
}, dataOption);
snapshotCmd.AddCommand(snapshotCreateCmd);

var snapshotListCmd = new Command("list", "List snapshots");
snapshotListCmd.AddOption(sealedPasswordStdinOpt);
snapshotListCmd.SetHandler(async (data) =>
{
    Environment.Exit(await SnapshotCommand.HandleListAsync(data));
}, dataOption);
snapshotCmd.AddCommand(snapshotListCmd);

var fileIdArg = new Argument<string>("file-id-or-name", "File name or ID");
var snapshotRestoreNetworkCmd = new Command("restore-network", "Restore a snapshot from this vault across the network; a different vault cannot be opened by any password");
snapshotRestoreNetworkCmd.AddArgument(fileIdArg);
snapshotRestoreNetworkCmd.SetHandler(async (data, fileId) =>
{
    Environment.Exit(await SnapshotCommand.HandleRestoreNetworkAsync(data, fileId));
}, dataOption, fileIdArg);
snapshotCmd.AddCommand(snapshotRestoreNetworkCmd);

var fileArg = new Argument<string>("file-name", "Path or name of snapshot file");
var snapshotRestoreStandaloneCmd = new Command("restore-standalone", "Restore a snapshot from this vault locally and wipe network identity; a different vault cannot be opened by any password");
snapshotRestoreStandaloneCmd.AddArgument(fileArg);
snapshotRestoreStandaloneCmd.SetHandler(async (data, fileName) =>
{
    Environment.Exit(await SnapshotCommand.HandleRestoreStandaloneAsync(data, fileName));
}, dataOption, fileArg);
snapshotCmd.AddCommand(snapshotRestoreStandaloneCmd);

root.AddCommand(snapshotCmd);

// ─── bmb blind ──────────────────────────────────────────────────────────────

BlindCommand.AddTo(root, dataOption);

// ─── bmb node rekey ─────────────────────────────────────────────────────────

var nodeCmd = new Command("node", "This node's identity");
var nodeRekeyReasonOption = new Option<string?>("--reason", "Why (kept in the audit log and the rotation event)");
var nodeRekeyCmd = new Command("rekey", "Give this node a new identity key in place; it keeps its id, data and peers");
nodeRekeyCmd.AddOption(nodeRekeyReasonOption);
nodeRekeyCmd.SetHandler(async (reason) =>
{
    Environment.Exit(await NodeRekeyCommand.HandleAsync(reason));
}, nodeRekeyReasonOption);
nodeCmd.AddCommand(nodeRekeyCmd);
root.AddCommand(nodeCmd);

// ─── bmb dek-rotate ─────────────────────────────────────────────────────────

var dekRotateCmd = new Command("dek-rotate", "DEK rotation management (Phase B6)");

var dekProposeCmd = new Command("propose", "Propose a DEK rotation");
dekProposeCmd.SetHandler(async () =>
{
    Environment.Exit(await DekRotateCommand.HandleProposeAsync());
});
dekRotateCmd.AddCommand(dekProposeCmd);

var dekAcceptEventIdArg = new Argument<string>("commit-event-id", "Commit event ID from propose");
var dekAcceptCmd = new Command("accept", "Accept and execute a proposed DEK rotation");
dekAcceptCmd.AddArgument(dekAcceptEventIdArg);
dekAcceptCmd.SetHandler(async (eventId) =>
{
    Environment.Exit(await DekRotateCommand.HandleAcceptAsync(eventId));
}, dekAcceptEventIdArg);
dekRotateCmd.AddCommand(dekAcceptCmd);

var dekProgressCmd = new Command("progress", "Show current DEK rotation progress");
dekProgressCmd.SetHandler(async () =>
{
    Environment.Exit(await DekRotateCommand.HandleProgressAsync());
});
dekRotateCmd.AddCommand(dekProgressCmd);

var dekCancelEventIdArg = new Argument<string>("event-id", "Rotation event ID to cancel");
var dekCancelCmd = new Command("cancel", "Cancel a proposed DEK rotation");
dekCancelCmd.AddArgument(dekCancelEventIdArg);
dekCancelCmd.SetHandler(async (eventId) =>
{
    Environment.Exit(await DekRotateCommand.HandleCancelAsync(eventId));
}, dekCancelEventIdArg);
dekRotateCmd.AddCommand(dekCancelCmd);

root.AddCommand(dekRotateCmd);

// ─── bmb restore ────────────────────────────────────────────────────────────

var restoreCmd = new Command("restore", "Restore process management");

var restoreStatusCmd = new Command("status", "Current restore state");
restoreStatusCmd.SetHandler(async (data) =>
{
    Environment.Exit(await SnapshotCommand.HandleRestoreStatusAsync(data));
}, dataOption);
restoreCmd.AddCommand(restoreStatusCmd);

root.AddCommand(restoreCmd);

// ────────────────────────────────────────────────────────────────────────────

// ─── bmb user ───────────────────────────────────────────────────────────────

// bmb user reset-password: "Forgot your password? Use a recovery key" from the host's command line.
// Secrets are never arguments: stdin (--recovery-key-stdin: line 1 the key, line 2 the new password) or a
// terminal prompt with no echo.
var userNameOpt = new Option<string>("--user", "Username of the superadmin whose password to reset") { IsRequired = true };
var recoveryKeyStdinOpt = new Option<bool>("--recovery-key-stdin",
    "Read the recovery key (line 1) and the new password (line 2) from stdin instead of asking on the terminal");
var userHintOpt = new Option<string?>("--hint",
    "Password hint (required): shown on the sign-in page if the password is forgotten. Required with --recovery-key-stdin, asked for otherwise.");
var userResetPasswordCmd = new Command("reset-password", "Set a new password for a superadmin, proving it with a recovery key");
userResetPasswordCmd.AddOption(userNameOpt);
userResetPasswordCmd.AddOption(recoveryKeyStdinOpt);
userResetPasswordCmd.AddOption(userHintOpt);
userResetPasswordCmd.SetHandler(async (data, user, keyStdin, hint) =>
{
    Environment.Exit(await UserCommand.HandleResetPasswordAsync(data, user, keyStdin, hint));
}, dataOption, userNameOpt, recoveryKeyStdinOpt, userHintOpt);

var userCmd = new Command("user", "User management");
userCmd.AddCommand(userResetPasswordCmd);

// bmb user remove-superadmin (release 2.12.0): starts the removal process of a superadmin through the running node, with the acting
// administrator's own password (a prompt with no echo, or --password-stdin; never an argument).
var removeNameArg = new Argument<string>("name", "User name of the superadmin to remove");
var removeDemoteOpt = new Option<string?>("--demote-to", "They stay as an ordinary user with this role at the end of the removal");
var removeDeleteOpt = new Option<bool>("--delete", "The account is deleted at the end of the removal");
var removeAsOpt = new Option<string?>("--as", "Your user name: the superadmin who removes them (your own password confirms it)");
var removeOpenRoleOpt = new Option<bool>("--open-role", "With --demote-to an open role: yes, they may see everything that role sees");
var removeFolderOpt = new Option<string[]>("--folder", "With --demote-to user: a folder id they may see (append ':ro' for read-only); repeat for more")
    { AllowMultipleArgumentsPerToken = false };
var removePasswordStdinOpt = new Option<bool>("--password-stdin", "Read your password from the first line of stdin");
var userRemoveSuperadminCmd = new Command("remove-superadmin", "Start the removal of a superadmin (it cannot be cancelled once it starts)");
userRemoveSuperadminCmd.AddArgument(removeNameArg);
userRemoveSuperadminCmd.AddOption(removeDemoteOpt);
userRemoveSuperadminCmd.AddOption(removeDeleteOpt);
userRemoveSuperadminCmd.AddOption(removeAsOpt);
userRemoveSuperadminCmd.AddOption(removeOpenRoleOpt);
userRemoveSuperadminCmd.AddOption(removeFolderOpt);
userRemoveSuperadminCmd.AddOption(removePasswordStdinOpt);
userRemoveSuperadminCmd.SetHandler(async context =>
{
    var r = context.ParseResult;
    Environment.Exit(await OffboardingCommand.RemoveSuperadminAsync(
        r.GetValueForOption(dataOption)!, r.GetValueForArgument(removeNameArg), r.GetValueForOption(removeDemoteOpt), r.GetValueForOption(removeDeleteOpt),
        r.GetValueForOption(removeAsOpt), r.GetValueForOption(removeOpenRoleOpt), r.GetValueForOption(removeFolderOpt), r.GetValueForOption(removePasswordStdinOpt)));
});
userCmd.AddCommand(userRemoveSuperadminCmd);
root.AddCommand(userCmd);

// ─── bmb offboarding ────────────────────────────────────────────────────────

var offboardingCmd = new Command("offboarding", "The removal of a superadmin: where it stands, and running it on");
var offboardingIdArg = new Argument<string?>("process-id", () => null, "The removal (all removals when left out)");
var offboardingStatusCmd = new Command("status", "Where a removal stands and what it waits for");
offboardingStatusCmd.AddArgument(offboardingIdArg);
offboardingStatusCmd.SetHandler(async (data, id) =>
{
    Environment.Exit(await OffboardingCommand.StatusAsync(data, id));
}, dataOption, offboardingIdArg);
offboardingCmd.AddCommand(offboardingStatusCmd);

var continueIdArg = new Argument<string>("process-id", "The removal to run on");
var continueAsOpt = new Option<string?>("--as", "Your user name, when the review or the master-key change needs a superadmin");
var continueAcceptReviewOpt = new Option<bool>("--accept-review", "Take the pre-selected choice of every review item still open, except the superadmins");
var continueKeepOpt = new Option<string[]>("--keep", "Keep this review item (e.g. superadmin:12); repeat for several") { AllowMultipleArgumentsPerToken = false };
var continuePasswordStdinOpt = new Option<bool>("--password-stdin", "Read your password from the first line of stdin");
var continueServerCleanOpt = new Option<string[]>("--server-clean", "<node id>=<fingerprint shown on that server>: you checked that shared server; repeat for several") { AllowMultipleArgumentsPerToken = false };
var offboardingContinueCmd = new Command("continue", "Run every step of a removal that can run now");
offboardingContinueCmd.AddArgument(continueIdArg);
offboardingContinueCmd.AddOption(continueAsOpt);
offboardingContinueCmd.AddOption(continueAcceptReviewOpt);
offboardingContinueCmd.AddOption(continuePasswordStdinOpt);
offboardingContinueCmd.AddOption(continueKeepOpt);
offboardingContinueCmd.AddOption(continueServerCleanOpt);
offboardingContinueCmd.SetHandler(async (data, id, actingUser, acceptReview, passwordStdin, keep, serverClean) =>
{
    Environment.Exit(await OffboardingCommand.ContinueAsync(data, id, actingUser, acceptReview, passwordStdin, keep: keep, serverClean: serverClean));
}, dataOption, continueIdArg, continueAsOpt, continueAcceptReviewOpt, continuePasswordStdinOpt, continueKeepOpt, continueServerCleanOpt);
offboardingCmd.AddCommand(offboardingContinueCmd);
root.AddCommand(offboardingCmd);

// ─── bmb vault ──────────────────────────────────────────────────────────────

VaultCommand.AddTo(root, dataOption, sealedPasswordStdinOpt);

// ─── bmb rekey ──────────────────────────────────────────────────────────────

var rekeyPasswordStdinOpt = new Option<bool>("--password-stdin", "Read the owner's password from the first line of stdin");
var rekeyProgressJsonOpt = new Option<bool>("--progress-json", "One JSON line per progress event on stdout");
var rekeyCmd = new Command("rekey", "Re-key the whole vault under a fresh key, offline (the node must be stopped)");
rekeyCmd.AddOption(rekeyPasswordStdinOpt);
rekeyCmd.AddOption(rekeyProgressJsonOpt);
rekeyCmd.SetHandler(async (data, passwordStdin, progressJson) =>
{
    Environment.Exit(await RekeyCommand.HandleAsync(data, passwordStdin, progressJson));
}, dataOption, rekeyPasswordStdinOpt, rekeyProgressJsonOpt);
root.AddCommand(rekeyCmd);

// ─── bmb sync ───────────────────────────────────────────────────────────────
// The metadata activation of Step A (docs/design/step-a-spec.md 5.3, 5.4), through the running node's Api.

var syncCmd = new Command("sync", "Sync of this node with its network");
var readinessCmd = new Command("readiness", "Can metadata encryption be switched on? Lists every device and what blocks it");
readinessCmd.SetHandler(async (data) =>
{
    Environment.Exit(await SyncActivationCommand.ReadinessAsync(data));
}, dataOption);
syncCmd.AddCommand(readinessCmd);

var activatePasswordStdinOpt = new Option<bool>("--password-stdin", "Read the master password from the first line of stdin");
var activateYesOpt = new Option<bool>("--yes", "Confirm the one-way switch (going back is not possible from the node; take your own offline backup first if you want one).");
var activateCmd = new Command("activate", "Switch metadata encryption on for the whole network (one way)");
activateCmd.AddOption(activatePasswordStdinOpt);
activateCmd.AddOption(activateYesOpt);
activateCmd.SetHandler(async (data, passwordStdin, yes) =>
{
    var resolved = BeeMemoryBank.Cli.PasswordInput.Resolve(null, passwordStdin, "Master password: ",
        Console.In, Console.IsInputRedirected, Console.Error);
    if (resolved is null) Environment.Exit(1);
    Environment.Exit(await SyncActivationCommand.ActivateAsync(data, resolved!, yes));
}, dataOption, activatePasswordStdinOpt, activateYesOpt);
syncCmd.AddCommand(activateCmd);
root.AddCommand(syncCmd);

var accountsHomeCmd = new Command("accounts-home", "View or set the network's single accounts node");
var accountsHomeGetCmd = new Command("get", "Show the current accounts node");
accountsHomeGetCmd.SetHandler(async (data) =>
{
    Environment.Exit(await AccountsHomeCommand.GetAsync(data));
}, dataOption);
var accountsHomeNodeIdOpt = new Option<Guid>("--node-id", "Node ID of the full node where accounts are managed") { IsRequired = true };
var accountsHomeSetCmd = new Command("set", "Set the accounts node (takes effect once unlocked)");
accountsHomeSetCmd.AddOption(accountsHomeNodeIdOpt);
accountsHomeSetCmd.SetHandler(async (data, nodeId) =>
{
    Environment.Exit(await AccountsHomeCommand.SetAsync(data, nodeId));
}, dataOption, accountsHomeNodeIdOpt);
accountsHomeCmd.AddCommand(accountsHomeGetCmd);
accountsHomeCmd.AddCommand(accountsHomeSetCmd);
root.AddCommand(accountsHomeCmd);

// A refusal of an encrypted folder is one sentence and exit code 1, not an unhandled exception.
return await new CommandLineBuilder(root)
    .UseDefaults()
    .UseExceptionHandler((ex, context) =>
    {
        if (ex is BeeMemoryBank.Cli.CliVaultException)
        {
            Console.Error.WriteLine(ex.Message);
            context.ExitCode = 1;
            return;
        }
        Console.Error.WriteLine(ex.ToString());
        context.ExitCode = 1;
    })
    .Build()
    .InvokeAsync(args);

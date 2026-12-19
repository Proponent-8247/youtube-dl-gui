**AI derived fixes & features -- ChatGPT 5.6-Sol  Extra-High and now 6.x Extra-High**

# youtube-dl-gui
GUI for [yt-dlp](https://github.com/yt-dlp/yt-dlp) ([youtube-dl](https://github.com/ytdl-org/youtube-dl) and [yt-dlc](https://github.com/blackjack4494/yt-dlc) are supported, but yt-dlp is suggested) + [ffmpeg](https://ffmpeg.org/) (ffmpeg.exe & ffprobe.exe) which is used for converting. [AtomicParsley](http://atomicparsley.sourceforge.net/) may be required for embedding data into files.

![it looks like this!!](preview.png)  
<sup>it may look different between versions, additionally, the download form in the screenshot is the extended download form.</sup>

The goal of youtube-dl-gui is to make it as accessible to as many people as possible, with as many arguments added as options as I use them... or get requested to add them. If at all.

Power users can customize many provider options through custom arguments. The application still controls the source URL, output location, and mandatory safety, archive, and authentication options where applicable. Protected Download History rejects options that would bypass its integrity rules.

Additionally, [userscripts](USERSCRIPTS.md) can be used in conjunction with this program to extend functionality.

# Prerequisites
A Windows computer (or any computer) that has support for the **[.NET Framework 4.7.2 runtime](https://dotnet.microsoft.com/en-us/download/dotnet-framework/net472)**.

Youtube-dl (or any fork) may require ffmpeg to be present along side it.

# Usage
**On first start, be sure to read the dialogs.**

This program won't run without youtube-dl being in either the same directory as youtube-dl-gui, or in the system's PATH. It's designed to download youtube-dl for you if it does not find one.

If you want to use a schema, feel free to build your own using [the following useable replacement flags](https://github.com/ytdl-org/youtube-dl/blob/master/README.md#output-template) (perhaps i'll add a friendly way of building your own), or just stick to one of the default ones.

Downloading with custom formats and converting in any way will require FFmpeg, which you can download and put the files in "ffmpeg/bin/*.exe" in with the same directory as youtube-dl-gui or extract it anywhere and put the bin directory into your windows PATH.

The static paths for youtube-dl and ffmpeg may be set, which will allow you to select the executable, for youtube-dl, and/or the directory, for ffmpeg.

Website-folder separation uses only parsed HTTP(S) hostnames, never embedded credentials, ports or URL paths. By default, known DNS suffixes group at the registrable domain (including private suffixes such as github.io); enable subdomain folder names to keep the complete hostname. Unknown suffixes, IP literals and internationalized hosts retain their complete normalized host identity rather than guessing. Existing library directories are not renamed.

Domain grouping embeds a pinned copy of the [Public Suffix List](https://publicsuffix.org/), from [upstream commit 12c041cdee5e0c1f58bbb79e9b5bb8866d556023](https://github.com/publicsuffix/list/commit/12c041cdee5e0c1f58bbb79e9b5bb8866d556023), licensed under [MPL-2.0](youtube-dl-gui/Resources/PublicSuffix/LICENSE-MPL-2.0.txt). The corresponding unmodified list and license are available in [Resources/PublicSuffix](youtube-dl-gui/Resources/PublicSuffix/) and embedded in the application; no live suffix service is queried.

There are 2 ways to download media; the quick downloader and the extended downloader.

## Quick downloader
This is the original download form, and while doesn't provide specific formats to choose from, it relies on the main forms (or saved settings) to gather requested formats. It lays all the hard work onto youtube-dl to figure out the best formats for you. This is the only form that supports mass downloading (playlist, channel, etc) due to its' agnostic approach to formats and qualities.

## Extended downloader
This form gives you more information about the media you requested, such as all available formats, and any unknown formats that can additionally be downloaded. It also supports custom arguments, but if that is your choice of download, it'd be faster to use the quick downloader. It does not support mass downloading (playlist, channel, etc) and most likely will not work in that way.

# Custom Arguments
For normal quick and extended yt-dlp downloads, youtube-dl-gui generates the output template and its own options first, then appends applicable custom options, protected Download History/archive requirements, and private authentication configuration. The source URL is passed **last** as a separate `-- <escaped URL>` operand so option-like URLs cannot be interpreted as switches. The precise set of generated options depends on the download mode.

A simplified illustrative ordering is:

`yt-dlp.exe -o "C:\Users\User\Downloads\%(title)s-%(id)s.%(ext)s" <app-generated options> <custom options> <history/auth options when enabled> -- "https://awebsite.tld/video.html"`

Protected Download History may refuse conflicting or unsafe custom options instead of silently allowing them to override output, archive, or execution controls. Specialized mostly-custom/archive flows can use a different internal order. Converter/FFmpeg arguments are a separate contract, for example:

Native Download History archives must contain at most 250,000 physical records and 16 MiB of UTF-8 input, with at most 8,192 characters per record. Combined unique identities from the primary archive, backup and session/recovery ledger must fit the same record and serialized-byte budget. These limits protect 32-bit as well as 64-bit processes. Over-budget histories are refused without truncation or automatic replacement from a smaller backup; preserve the files before reorganizing the library. Larger libraries require a future bounded disk-backed history implementation.

`ffmpeg.exe -i "C:\Users\User\Downloads\VideoToConvert.ext" <conversion options> "C:\Users\User\Downloads\FileOutput.ext"`

For ordinary downloads, custom options are added to the generated command, not given unconditional precedence over the application's protected settings.

## Single-instance forwarding

The running application accepts secondary-instance commands over a local named pipe scoped to the current Windows user and session. Both endpoints check the kernel-reported peer process, executable path, user SID and integrity level; the old unauthenticated window-message command route is disabled. Requests have a 1 MiB payload ceiling and the receiver admits at most 64 pending UI commands. Instances from a different executable path, user or integrity level are not allowed to forward commands. This is protection against spoofed IPC senders, not isolation from arbitrary code already executing inside the application or an attacker able to modify its executable.

## Application updater communication

The packaged application starts its updater with a one-use local named pipe. Both sides verify the kernel-reported pipe peer against the retained expected process handle; the update packet and shutdown authorization travel over that connection, not window messages. Update metadata is bounded and frozen after validation, the replacement target remains the live parent's executable, and the updater waits for explicit authorization and parent exit. Unauthenticated or legacy parent-coupled window messages cannot supply metadata or request shutdown.

## Settings persistence

Settings Save stages the complete configuration in a sibling profile and atomically publishes it only after all changed values have been written and validated. A failed staging operation restores the changed in-memory settings and retains the prior INI. Provider and updater preferences remain unsaved until Save; save or revert changes before starting a tool update. Close processing windows and allow background operations to finish before saving settings. Automatic provider deletion on shutdown is unsupported: the old hidden setting has been removed, and legacy INI values are ignored rather than used to delete installed executables. If an unrelated process renames an INI into place during publication, its displaced file is retained for recovery.

## Thumbnail resource isolation

Thumbnail fetches accept only public HTTP/HTTPS destinations on standard ports, without credentials in the URL. The application resolves and validates each destination, rejects private/special-use or mixed public/private DNS answers, connects to the selected numeric address, and retains the original hostname for HTTP and TLS certificate validation. Automatic redirects, proxies, ambient cookies and credentials are disabled for this client. At most five individually validated redirects are allowed; HTTPS-to-HTTP downgrades are refused. Private-network thumbnails, nonstandard ports and proxy-only connections are intentionally unsupported. These restrictions are for the thumbnail client, not a guarantee about routing policy imposed by the operating system or arbitrary provider downloads.

Remote preview data is decoded by FFmpeg only after it is attached to a required Windows job with a 256 MiB committed-memory ceiling (including child processes). Encoded responses and normalized output are limited to 16 MiB, the decoder is limited to 16 Mi pixels and single-threaded operation, and the normalized PNG dimensions are checked before GDI+ decoding. Image data enters through stdin, with a restricted input format/protocol list; unsupported formats or systems that cannot attach the required job do not fall back to unrestricted decoding. This is resource containment, not a sandbox or a substitute for validating the network destination.

## Batch admission limits

File and clipboard imports share byte, line-count, and line-length limits. Each legacy download queue is capped at 2,000 entries and 2 Mi characters of combined input links and custom arguments; each extended queue is capped at 2,000 entries and 2 Mi characters of links. Individual links and legacy custom argument fields are capped at 32,768 characters. Repeated imports cannot bypass these admission limits. The legacy importer rejects an over-capacity import before adding any rows and skips duplicate links. Extended queues refuse new entries at capacity, and removal is suspended while metadata resolution is running to avoid releasing capacity for work still owned by the resolver. These are input-admission limits, not a claim that resolved metadata has the same memory footprint.

## Temporary sensitive state

Provider authentication configuration and raw session diagnostics are written only into current-user/SYSTEM private temporary directories tagged with the originating process lifetime. Startup removes stale directories only after checking ownership, ACLs, process creation time, expected contents, and file/link type; it never recursively deletes unknown contents or removes state belonging to a live process. Raw diagnostics may contain secrets; exported logs are not automatically deleted. Old versions used untagged authentication directories and legacy session-log names: review those manually after closing all older instances, because the new cleanup cannot establish their ownership/liveness with the same guarantees. If a file is locked or ownership is ambiguous, cleanup leaves it intact and can retry on the next startup.

## Error reporting

The quick downloader, extended downloader and converter display only the most recent 1,048,576 UTF-16 characters of transfer output. An explicit truncation notice appears when older visible output is discarded; the separate session-history export retains its own existing budget and retention rules.

Application-update stubs are extracted to unique current-user/SYSTEM private temporary directories, verified against the embedded build hash, and launched without overwriting the installation's old `youtube-dl-gui-updater.exe`. The existing startup cleanup preference applies only to stale, owned private stubs; cleanup defers while an updater may still be running and preserves foreign, locked or ambiguous objects. Review legacy standalone updater files manually.

The main application writes only the latest eligible exception to `error.log` when error-file logging is enabled. Older timestamped `ex_*.log` files are not automatically deleted. Detailed-error dialogs can be disabled without changing the diagnostic content of eligible file logs. Suppression applies to nonfatal, nonretriable errors, including thread exceptions; retryable and terminating errors remain visible and are eligible for file logging. The standalone updater retains its separate logging contract.

# Compatible sites
Each fork may have differences in compatible sites. It's recommended to do your own research. Or just try it, and see if it works. The worst that can happen is you blow up.

# Compiling
The project is built with any compiler that supports C# 12, .NET Framework 4.7.2, and WinForms.

The `Debug` configuration may disable certain actions from working. But it's the debug config, what do you expect?

# Dependancies
This project aims to be as independant as possible, losing functionaity in favor of portability, but functions that can be replaced with internal functions have and will be replaced.

## Linux
This project isn't targetting users who run Linux or GNU. It may be possible to run using Wine or Mono, but I wouldn't hold my breath.

# Contributing
For translation contributions, check the existing locale files in [`Languages/`](Languages/) and use [`Languages/English.ini`](Languages/English.ini) as the reference for translation keys and placeholders. Submit new or updated `.ini` files in `Languages/`, preserving key names and required placeholder syntax so the application can load them.

For anyone looking to contribute to the code, make a pull request with the changed code.

Finally, contributions to the project through alternative means, like `Userscripts` or browser extensions to increase functionality of using the program are welcome through pull requests for review & merge. You can create a pull-request to add a link to your user-script by editing the [userscripts markdown file](USERSCRIPTS.md) and adding your userscript(s), your username, and the sites supported to the main grid.

# What is that hyphen in the version number?
It deontes that the version is a preview version (internally called a beta version).

Something marked as `1.0.0` is not a preview version, but `1.0.1-1` is a preview version. Similarly, `1.0.1` is NOT a preview version because there's no hypened number appended to it.

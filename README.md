<img src="src/BacnetBrowser.App/Assets/BacnetBrowser.svg" width="64" alt="">

# BACnet Browser

A rewrite of the original C++ Builder tool in C# on .NET 10, with Avalonia for the user interface.
It runs on Windows, macOS and Linux from the same code.

<img src="src/Screenshot 2026-12-30 141718.png" width="1024" alt="">

## Download

Ready-to-run downloads are on the [Releases](https://github.com/stevereids/bacnet-browser/releases)
page. They need nothing else installed.

| System | File |
|---|---|
| Windows | `BacnetBrowser.exe` |
| Mac with Apple silicon (M1 or later) | `BacnetBrowser-macos-arm64.zip` |
| Mac with an Intel processor | `BacnetBrowser-macos-x64.zip` |
| Linux PC | `BacnetBrowser-linux-x64.tar.gz` |
| Linux on 64-bit ARM, such as Raspberry Pi OS 64-bit | `BacnetBrowser-linux-arm64.tar.gz` |

None of them are signed by a registered developer, so the system may object the first time:

- **Windows:** SmartScreen may show a warning. Select More info, then Run anyway.
- **macOS 14 or later:** unzip the file and move BACnet Browser to Applications. Open it, and when macOS
  refuses, go to System Settings > Privacy & Security and select Open Anyway. If it then asks about
  finding devices on local networks, select Allow, or no BACnet devices will be found.
- **Linux:** needs a desktop. Unpack the file and run the program inside:

  ```
  tar -xzf BacnetBrowser-linux-x64.tar.gz
  ./BacnetBrowser/BacnetBrowser
  ```

## Run it from source

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
2. In this folder, run:

   ```
   dotnet run --project src/BacnetBrowser.App
   ```

The first run downloads the packages, so it needs internet access. You can also open
`BacnetBrowser.slnx` in Visual Studio 2026 or Rider and start `BacnetBrowser.App`.

To make a single Windows file that needs nothing installed:

```
dotnet publish src/BacnetBrowser.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

For the other systems, `bash tools/package.sh linux-x64 1.0.0` makes the download in `dist`. Use
`linux-arm64`, `osx-arm64` or `osx-x64` in the same way. The macOS ones have to be made on a Mac.

## Use it

| Action | How |
|---|---|
| Discover devices | File > Send 'Who-Is', or Ctrl+W |
| Find one device by instance | File > Find Device, or Ctrl+F |
| List a device's objects | Double-click the device |
| Discover devices from the tree | Right-click an empty part of the tree > Send Who-Is |
| Show an object's properties | Double-click the object |
| Read the properties again | F5, or right-click the property list > Refresh values |
| Write a property | Double-click its row |
| Read an object list again | Right-click the device > Read objects again |
| Open a device's own web page | Right-click the device > Open web page |
| Edit a schedule, notification class or similar | Right-click the object > Edit as JSON |
| Edit one complex property | Right-click its row > Edit as JSON |
| Upload a trend log, view it and save it as CSV | Right-click the trend log > Upload trend log |
| Set a device's clock from this computer | Right-click the device > Synchronise time |
| Read and edit a BBMD's broadcast distribution table | Right-click the device > BBMD table (BDT) |
| Export EDE files for one device | Right-click the device > Export EDE |
| Export EDE files for every device found | File > Export EDE |

The first start shows a disclaimer that has to be agreed to once, then opens Settings so that you can
pick the network adapter before anything is sent. The wording is in `src/BacnetBrowser.Core/Disclaimer.cs`.

## Connecting over BACnet/IP

- **Normal broadcast** (Foreign device empty): Port, normally 47808, is used for broadcast, unicast
  and listening. If another program has the port to itself, the status bar says so.
- **Foreign device** (Foreign device filled in): set Port to 0 so that any free local port is used.
  This lets it share a PC with a BBMD or a management station. A background timer re-registers with
  the BBMD at half the TTL.

The BACnet library does not pass on a BBMD's refusal, so a rejected registration looks the same as
no devices answering.

## Connecting over BACnet/SC

Set **Connection** to BACnet/SC in Settings. The browser then joins the site's BACnet Secure Connect
network as a node, and shows devices on the hub and behind any routers connected to it.

| Setting | What to enter |
|---|---|
| Primary hub | The hub's address, such as `wss://hub.example:4443` |
| Failover hub | The second hub's address, if the site has one |
| Certificate | This program's own certificate: `.pfx` or `.p12`, or `.pem`, `.crt` or `.cer` |
| Private key | The PEM key file. Leave empty for `.pfx` and `.p12`, which include it |
| Password | The password of the certificate or key file, if it has one |
| CA certificate | The certificate of the CA that issued the hub's certificate |

- The site's BACnet/SC administrator issues the certificate. To try it with
  [bacnet-sim](https://github.com/stevereids/bacnet-sim), `--sc-make-node browser` creates one.
- TLS 1.3 is required by the standard. Windows provides it from Windows 11 and Windows Server 2022.
  It works on the supported macOS and Linux versions.
- If the primary hub is lost, the failover hub is used, and the primary is tried again every minute.
- The hub's certificate must come from a CA in the CA certificate file and be in date. Its name is not
  compared with the address, and revocation lists are not checked.
- The password is saved encrypted for the current Windows user. On other systems it is not saved.
- All traffic goes through the hub. Direct connections between nodes are optional and not supported.
- BACnet/SC does not reveal a device's IP address, so **Open web page** only works for devices behind a
  router to BACnet/IP. The BBMD table option is left out.

## When nothing answers

If a search finds nothing, a window lists things to check, based on the current settings.

## Device web pages

Port 80 is tried first, then 443, for three seconds each. The page opens in your normal web browser.
A device behind a BACnet router usually has no IP address of its own, so the router's page opens instead.

## Settings for the tree

- **Add tree details** (off by default): shows the default property, normally the name, beside every
  object. Device names are always shown.
- **Colourise status** (off by default): colours each object's text by its status. Blue is fault,
  orange is overridden or commanded at priority 8 (manual operator), red is in alarm and magenta is
  out of service. If several apply, the first of these is shown.
  Colours are read when a device's objects are listed, and again for one object when its properties
  are read. They do not update by themselves.

## Editing complex properties as JSON

Schedules, calendars, notification classes, event enrolments, commands, loops, groups, trend logs,
structured views and multi-state objects have properties made of several parts. **Edit as JSON** shows
them together as text:

```
"monday": [ { "time": "06:30:00", "value": { "real": 21.5 } }, { "time": "18:00:00", "value": null } ]
```

- The text is checked as you type. A mistake is described with its line or its place, and **Write to
  Device** stays off until it is put right. **Revert** goes back to the values last read.
- Only properties you changed are written. They are then read back and compared.
- Values that can be of any type keep it beside them, as in `{ "real": 21.5 }` or `{ "enumerated": 1 }`.
  `null` releases a schedule's output to its default.
- `*` in a date or time means any. Dates can also use `odd` and `even` months, and `last`, `odd` and
  `even` days.
- A property with a structure the program does not know is shown tag by tag, as in `{ "[2]": "0A" }`.
  If it could not be written back exactly as it was read, it is not offered for editing.
- Writes are not segmented. An array too big for one message is written entry by entry, so a failure
  part-way leaves the earlier entries changed. The window says so if that happens.

The structures are defined in `src/BacnetBrowser.Core/Shapes.cs`.

## Trend logs

The whole buffer of a Trend Log or Trend Log Multiple is uploaded, oldest record first. Changes such
as "log disabled", "buffer purged" and clock changes appear in the Status column. Times are the
device's own and are not converted.

## Time synchronisation

The time is sent to the chosen device only, as local time or UTC. BACnet devices do not acknowledge
it, so the browser reads the device's clock back half a second later and shows it in the status bar.

## BBMD tables

The Broadcast Distribution Table is read straight from the device's IP address, which you can change
at the top of the window. Entries can be edited, added and removed. Writing replaces the whole table,
so the changes are listed for you to confirm first, and the table is read back afterwards.

- A mask of 255.255.255.255 is usual: broadcasts go to the other BBMD, which passes them on.
- Every BBMD in the group normally needs the same table, including an entry for itself. Only the
  device you chose is changed.
- Newer devices often refuse this message and are configured through their Network Port object or
  the manufacturer's tool instead. The table can usually still be read.

## EDE export

Three files are written: the one you name, and two more with `StateTexts` and `UnitTexts` added to
its name. Files already there with those names are replaced. Present-value-default, settable,
supports-COV and vendor-specific-address are left empty. A device that stops answering is left out and named in the
status bar.

## Property names

Descriptions for vendor-specific properties come from `property-names.txt`, read at start-up.
File > Open Property Names File opens it. Each line is `number = description`, and headings limit
which devices the lines below apply to:

```
[All]
111 = state flags

[Object Analog Input]
5000 = Sensor type

[Vendor 999]
5001 = Commissioning status

[Vendor 999, Object 130]
5001 = Controller mode
```

The most specific match wins, then the names built into the program, then the standard name. Over
1,000 Siemens (vendor 7) names are built in, from `src/BacnetBrowser.Core/VendorPropertyNames.txt`. Lines that cannot be read are reported in the
status bar and the rest still apply. To share one file between engineers, start the program with
`--properties <file>`.

On devices that support neither ReadPropertyMultiple nor the property-list property, the numbers
your own file lists for that vendor are also tried when an object is read.

## Making a release

Change `<Version>` in `Directory.Build.props` and push to `main`. GitHub Actions builds the app
on Windows, macOS and Linux, and on each one checks that it opens and can join a BACnet/SC hub. It then
publishes a release with that version number. Versions below
1.0 are marked as pre-releases. Pushes that leave the version alone are built but not released.

## Changing the look

Font sizes, row spacing and table styling are together in `src/BacnetBrowser.App/Look.cs`.

## Layout

| Folder | Contents |
|---|---|
| `src/BacnetBrowser.Core` | BACnet engine, value formatting and window logic. No reference to Avalonia |
| `src/BacnetBrowser.App` | Avalonia windows only |
| `tools/BacnetBrowser.Cli` | The same engine from the command line. Run it with no arguments for help |

`BacnetSession` works with any `IBacnetTransport`. `BrowserIpTransport` is BACnet/IP and `ScTransport`
is BACnet/SC. The build joins a BACnet/SC hub on every system to check it, using `tools/test-sc.ps1`,
and checks broadcasts on macOS and Linux with `tools/test-broadcast.py`.

## Licence

BACnet Browser is released under the [MIT licence](LICENSE), copyright 2026 Steve Reid.

The downloads contain other open-source components, listed with their licences in
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). Each release includes that file; keep it with
the program if you pass a copy on. The build fails if a bundled package has no notice, so adding a
dependency means adding its licence there too.

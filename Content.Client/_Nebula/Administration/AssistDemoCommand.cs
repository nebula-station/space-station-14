// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

#if DEBUG
using System.IO;
using System.Linq;
using Content.Client.Administration.Managers;
using Content.Client.UserInterface.Systems.Bwoink;
using Content.Shared._Nebula.Administration;
using Content.Shared._Nebula.CCVar;
using Content.Shared.Administration;
using Content.Shared.Administration.Events;
using Robust.Client;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Shared.Configuration;
using Robust.Shared.Console;
using Robust.Shared.ContentPack;
using Robust.Shared.Network;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Timer = Robust.Shared.Timing.Timer;

namespace Content.Client._Nebula.Administration;

public sealed class AssistDemoCommand : IConsoleCommand
{
    [Dependency] private IBaseClient _client = default!;
    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IResourceManager _resources = default!;
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IClientAdminManager _admin = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IEntityManager _entities = default!;
    [Dependency] private IUserInterfaceManager _ui = default!;

    public string Command => "assistdemo";
    public string Description => "Opens the admin ahelp with fake tickets and briefings, no server needed";
    public string Help => "assistdemo";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (_client.RunLevel != ClientRunLevel.SinglePlayerGame)
            _client.StartSinglePlayer();

        ((ClientAdminManager) _admin).DemoBecomeHost();
        _cfg.SetCVar(NCCVars.AdminAssistInGameBriefings, true);
        _cfg.SetCVar(NCCVars.AdminAssistTicketsUi, true);

        var me = _player.LocalUser ?? new NetUserId(Guid.NewGuid());
        var alice = Player("Alice", "Алиса Смит", "Клоун", true);
        var bob = Player("Bob", "Боб Джонс", "Ассистент", false);
        var carl = Player("Carl", "Карл Ли", "Капитан", false);
        var dana = Player("Dana", "Дана Ким", "Врач", false);
        var eve = Player("Eve", "Ева Грин", "Офицер СБ", false);
        var players = new List<PlayerInfo> { alice, bob, carl, dana, eve };

        var controller = _ui.GetUIController<AHelpUIController>();
        controller.UIHelper?.Dispose();
        var helper = new AdminAHelpUIHandler(me);
        controller.UIHelper = helper;

        var bus = _entities.EventBus;
        bus.RaiseEvent(EventSource.Network, new FullPlayerListEvent { PlayersInfo = players });

        Say(helper, bob, "меня убила Алиса на мостике, просто так");
        Say(helper, bob, "админы, ау");
        Say(helper, carl, "тут вообще всё сломалось, очень длинная история");
        Say(helper, dana, "можно ли врачу брать оружие?");
        Say(helper, eve, "клоун опять устроил хаос");

        var cited = new Dictionary<string, string>
        {
            ["L2"] = "Alice: он первый начал",
            ["L3"] = "Alice -> Bob 40",
        };

        Brief(bus, bob, 1, Full(), "ОБЫЧНЫЙ", false, cited, alice, bob);
        Brief(bus, carl, 2, Long(), "ВЫСОКИЙ", false, cited, alice, carl);
        Brief(bus, dana, 3, Minimal(), null, false, new(), dana);
        Brief(bus, eve, 4, Full(), "ОБЫЧНЫЙ", true, cited, alice, eve);

        helper.Open(bob.SessionId, false);
        Timer.Spawn(TimeSpan.FromSeconds(1), () =>
        {
            if (helper.Window is not { } window)
                return;

            if (args.Contains("min"))
                window.SetSize = window.MinSize;
            window.OpenCentered();
        });

        if (!args.Contains("shot"))
            return;

        var order = new List<PlayerInfo> { bob, carl, dana, eve, alice };
        for (var i = 0; i < order.Count; i++)
        {
            var player = order[i];
            var index = i;
            Timer.Spawn(TimeSpan.FromSeconds(2 + index * 1.5), () =>
            {
                helper.Control?.SelectChannel(player.SessionId);
                if (args.Contains("dump") && index == 0)
                    Timer.Spawn(TimeSpan.FromSeconds(0.5), () => Dump(helper.Window!, 0));
                Timer.Spawn(TimeSpan.FromSeconds(0.7), () => _clyde.Screenshot(ScreenshotType.Final,
                    image => Save(image, $"assistdemo-{index}-{player.Username}.png")));
            });
        }

        Timer.Spawn(TimeSpan.FromSeconds(4 + order.Count * 1.5), () => shell.ExecuteCommand("quit"));
    }

    private static void Dump(Control control, int depth)
    {
        if (depth > 9 || !control.Visible)
            return;

        Logger.GetSawmill("assistdemo").Info($"{new string(' ', depth * 2)}{control.GetType().Name} {control.Name} size={control.Size} desired={control.DesiredSize} min={control.MinSize}");
        foreach (var child in control.Children)
            Dump(child, depth + 1);
    }

    private void Save(Image<Rgb24> image, string name)
    {
        var dir = new ResPath("/Screenshots");
        if (!_resources.UserData.IsDir(dir))
            _resources.UserData.CreateDir(dir);

        using var file = _resources.UserData.Open(dir / name, FileMode.Create, FileAccess.Write, FileShare.None);
        image.SaveAsPng(file);
    }

    private static PlayerInfo Player(string username, string character, string job, bool antag)
    {
        return new PlayerInfo(username, character, character, job, antag, null, null, 0, null,
            new NetUserId(Guid.NewGuid()), true, true, false, TimeSpan.FromHours(antag ? 2 : 300));
    }

    private static void Say(AdminAHelpUIHandler helper, PlayerInfo player, string text)
    {
        helper.Receive(new SharedBwoinkSystem.BwoinkTextMessage(player.SessionId, player.SessionId,
            $"{player.Username}: {text}", playSound: false));
    }

    private static void Brief(
        IEventBus bus,
        PlayerInfo channel,
        long id,
        AdminAssistBriefingData data,
        string? priority,
        bool unreliable,
        Dictionary<string, string> cited,
        params PlayerInfo[] participants)
    {
        bus.RaiseEvent(EventSource.Network, new AdminAssistJobEvent(channel.SessionId, AdminAssistJobState.Done,
            string.Empty, data.Kind, null, true));
        bus.RaiseEvent(EventSource.Network, new AdminAssistBriefingEvent(channel.SessionId, id, 42, DateTime.UtcNow,
            data, priority, unreliable, cited, new HashSet<string> { "L3" },
            participants.Select(p => p.SessionId).ToList(), 0, false));
    }

    private static AdminAssistBriefingData Full()
    {
        return new AdminAssistBriefingData
        {
            Kind = "report",
            Title = "Убийство на мостике",
            Gist = "Bob утверждает, что его убила Alice. Логи это подтверждают [L3], но Alice говорит про самооборону [L2].",
            Confidence = "высокая",
            Draft = "Привет, разбираемся. Подожди немного.",
            Lines = new List<AdminAssistLine>
            {
                new("Логи", "Alice ударила Bob [L3]", AdminAssistLineMark.Logs),
                new("Заявки", "Bob писал про убийство", AdminAssistLineMark.Claims),
                new("Оценка", "неясно [L9]", AdminAssistLineMark.None),
            },
            Sources = new List<AdminAssistSource>
            {
                new("L2", "Чат", "Alice: он первый начал"),
                new("L3", "Урон", "Alice -> Bob 40"),
            },
            Steps = new List<AdminAssistStep>
            {
                new("Проверить логи урона", AdminAssistStepLink.Logs, "L3"),
                new("Спросить Alice", AdminAssistStepLink.None, string.Empty),
            },
        };
    }

    private static AdminAssistBriefingData Long()
    {
        return new AdminAssistBriefingData
        {
            Kind = "report",
            Title = "Очень длинное название заявки которое не должно ничего ломать при узком окне",
            Gist = string.Join(' ', Enumerable.Repeat("Длинный текст про то, что случилось в раунде.", 25)),
            Draft = string.Join(' ', Enumerable.Repeat("Длинный черновик ответа.", 15)),
            Lines = Enumerable.Range(0, 12)
                .Select(i => new AdminAssistLine($"Строка {i}", "Alice ударила Bob [L3]", AdminAssistLineMark.Logs))
                .ToList(),
        };
    }

    private static AdminAssistBriefingData Minimal()
    {
        return new AdminAssistBriefingData
        {
            Kind = "question",
            Gist = "Короткий вопрос про правила",
            NoDraft = "Отвечать не нужно",
        };
    }
}
#endif

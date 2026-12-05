// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

#if DEBUG
using Content.Shared.Administration;

namespace Content.Client.Administration.Managers;

public sealed partial class ClientAdminManager
{
    public void DemoBecomeHost()
    {
        _adminData = new AdminData { Active = true, Title = "demo", Flags = AdminFlagsHelper.Everything };
        AdminStatusUpdated?.Invoke();
        ConGroupUpdated?.Invoke();
    }
}
#endif

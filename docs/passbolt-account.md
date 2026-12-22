# A separate Passbolt account for RDP Hero

RDP Hero can only fetch what its Passbolt account can see. If malware ever gets hold of that account's key, it can only reach
the same entries. So give RDP Hero an account of its own instead of your everyday one, which may also open your mail, your bank
or the whole company.

## Set it up

1. Ask your Passbolt administrator for a second user, for example `alice-rdp@corp.local`. It needs its own mail address, and on a
   paid plan it may count as another user.
2. Finish its setup in a separate browser profile, because the Passbolt extension handles one account per profile. Choose a
   passphrase you use nowhere else. It protects the key file on your disk.
3. In your normal account, share only the server entries you connect to with the new user. **can read** is enough.
4. In RDP Hero, open **Settings** (Ctrl+,). If Passbolt is set up already, choose **Remove from this PC** first. Then set it up with
   the new user's id and private key.
5. Delete the exported private key file afterwards, or keep it somewhere safe that is not this PC.

An entry you did not share does not show up in RDP Hero. If a server suddenly asks for a password, check the sharing first.

It also helps to share server accounts that can do no more than the job needs. A domain administrator's password in the
separate account is still a domain administrator's password.

## If the PC was infected

Treat everything this account could see as known to someone else.

1. Work from another, clean PC.
2. Have the administrator remove the RDP Hero user in Passbolt. That stops its key from fetching anything new.
3. Change the passwords of every server entry it could see. They may have been copied already, and removing the user does not
   undo that.
4. Set up a new user with a new key once the PC is clean.

Changing only the passphrase is not enough. A stolen private key stays usable until the account no longer accepts it.

# Immich Drive

*[English version](README.md)*

Vos albums [Immich](https://immich.app) dans l'Explorateur Windows, en fichiers virtuels : ils apparaissent avec leur vraie taille et leur miniature, et ne sont téléchargés qu'à l'ouverture. Le fonctionnement est proche du client Nextcloud ou OneDrive.

![Fenêtre principale, avec deux albums synchronisés](docs/window.png)

> **Version bêta.** Testée de bout en bout avec un serveur Immich simulé (API v2 et v4), et utilisée pour l'instant sur un seul vrai serveur. Commencez par un petit album et gardez une sauvegarde de votre photothèque.
>
> Projet indépendant, sans lien avec l'équipe d'Immich.

## Fonctions

- Choix des albums à synchroniser, dans un dossier principal ou un dossier au choix pour chaque album
- Fichiers en ligne jusqu'à leur ouverture ; « Libérer de l'espace » et « Toujours conserver sur cet appareil » dans l'Explorateur
- Miniatures fournies par Immich, sans télécharger les originaux
- Synchronisation dans les deux sens : les photos et vidéos déposées sont envoyées et ajoutées à l'album, sans doublon
- Connexion par clé API seule, chiffrée sur votre PC par Windows (DPAPI)
- En français ou en anglais, selon la langue de Windows (modifiable dans les Réglages)
- Un seul petit exécutable, rien d'autre à installer, aucun droit administrateur

## Installation

Il faut Windows 10 (1809 ou plus récent) ou 11, 64 bits, et un disque local en NTFS.

1. Téléchargez `ImmichDrive.exe` depuis la [page Releases](https://github.com/pixel-mo-max/immich-drive/releases) et placez-le dans un dossier définitif.
2. Dans Immich, ouvrez Paramètres du compte, puis Clés API, et créez une clé avec ces permissions :
   `album.read`, `asset.read`, `asset.download`, `asset.view`, `asset.upload`, `albumAsset.create`, `albumAsset.delete`.
   Ajoutez `asset.delete` seulement si l'application doit pouvoir ressortir de la corbeille une photo que vous redéposez.
3. Lancez l'application, saisissez l'adresse du serveur et la clé, puis cochez vos albums.

L'exécutable n'est pas encore signé : Windows peut signaler un éditeur inconnu. Chaque version indique son empreinte SHA-256, à comparer avec `Get-FileHash ImmichDrive.exe`. Vous pouvez aussi le compiler vous-même en quelques secondes (voir plus bas).

## Que se passe-t-il quand...

| Vous... | Résultat |
|---|---|
| ouvrez un fichier virtuel | Il est téléchargé et reste sur le disque |
| ajoutez une photo ou une vidéo dans un dossier | Elle est envoyée et ajoutée à l'album |
| modifiez une photo | La nouvelle version est envoyée et remplace l'ancienne dans l'album ; l'original reste dans la photothèque |
| supprimez un fichier | Il est retiré de l'album, **jamais** de la photothèque. Une confirmation est demandée au-delà de 20 fichiers, ou si un album entier d'au moins 3 fichiers disparaît |
| déplacez un fichier vers le dossier d'un autre album | Il change aussi d'album dans Immich |
| retirez une photo d'un album dans Immich | Elle est supprimée du dossier (corbeille Windows si elle était téléchargée) |
| décochez un album, ou supprimez son dossier | La synchronisation s'arrête ; l'album reste intact dans Immich |
| renommez un fichier | Le nouveau nom reste local : Immich ne renomme pas les originaux |

## Limites connues

- L'application doit tourner pour ouvrir un fichier encore virtuel.
- Pour une Live Photo, seule l'image fixe est synchronisée.
- Les changements faits dans Immich arrivent en une minute environ.
- Le premier affichage d'un gros album est lent. Installer « Extensions d'images WebP » depuis le Microsoft Store peut aider.
- Les très gros albums (plusieurs milliers de photos) n'ont pas été testés.

## Désinstallation

Utilisez « Se déconnecter... » dans l'onglet Réglages, puis supprimez l'exécutable et `%APPDATA%\ImmichDrive`. Les fichiers déjà téléchargés sont conservés.

## Vie privée

L'application ne communique qu'avec le serveur Immich que vous indiquez. Il n'y a pas de télémétrie. Le journal, `%APPDATA%\ImmichDrive\ImmichDrive.log`, reste sur votre PC ; il contient des noms de fichiers et d'albums, relisez-le avant de le partager.

## Compilation

Aucun SDK n'est nécessaire : le compilateur C# fourni avec Windows suffit.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1          # dist\ImmichDrive.exe
powershell -ExecutionPolicy Bypass -File build.ps1 -Tests   # et dist\tests\Tests.exe
```

`Tests.exe` lance des essais de bout en bout avec de vrais fichiers virtuels et un serveur simulé, dans un dossier temporaire de votre profil. `Tests.exe --serve` lance le serveur simulé seul. Voir [CONTRIBUTING.md](CONTRIBUTING.md) (en anglais).

## À propos

Écrit avec l'aide d'un assistant IA (Claude). Relectures, signalements et corrections sont bienvenus.

Si l'application vous est utile, vous pouvez [m'offrir un café](https://ko-fi.com/maelo4279).

## Licence

Copyright (C) 2026 Maël. Distribué sous [licence publique générale GNU Affero, version 3](LICENSE), sans aucune garantie.

DeviceHaven network start (iPXE)
================================

These files start a PC from the network with Secure Boot on. They are downloaded when DeviceHaven is
built, from each project's own GitHub release, and checked against the SHA-256 hashes in
.github/workflows/build.yml. DeviceHaven doesn't change them.

shimx64.efi   iPXE's shim, signed by Microsoft (UEFI CA 2011 and 2023). It trusts the iPXE project's
              certificate and loads iPXE.
              https://github.com/ipxe/shim/releases/tag/ipxe-16.1  (ipxe-shimx64.efi)
              Source: https://github.com/ipxe/shim  Licence: BSD-style (see the source's COPYRIGHT file).

snponly.efi   iPXE, signed by the iPXE project, using the PC's own network driver.
              https://github.com/ipxe/ipxe/releases/tag/v2.0.0  (ipxeboot.tar.gz, ipxeboot/x86_64-sb/snponly.efi)
              Source: https://github.com/ipxe/ipxe  Licence: GNU GPL v2 or later, with the UEFI exception.

wimboot       Starts Windows PE from memory, signed by Microsoft.
              https://github.com/ipxe/wimboot/releases/tag/v2.9.0  (wimboot)
              Source: https://github.com/ipxe/wimboot  Licence: GNU GPL v2.

The server serves shimx64.efi as devicehaven-shimx64.efi and snponly.efi as devicehaven.efi over TFTP
(the shim finds iPXE by its own name), then an iPXE script, then wimboot and Windows PE over HTTP.

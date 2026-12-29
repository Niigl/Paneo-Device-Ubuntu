# Package of the already published binary, see packaging/build-rpm.sh.
# The single file bundle must not be touched: stripping it would cut off the appended assemblies.
%global debug_package %{nil}
%global __os_install_post %{nil}
%global _build_id_links none

Name:           paneo-device
Version:        %{pkg_version}
Release:        1
Summary:        Paneo device agent
License:        Proprietary
AutoReqProv:    no
Requires:       glibc, openssl-libs, systemd
Recommends:     bluez, NetworkManager

%description
Registers this device at a Paneo worker (CSR + fingerprint), waits for the approval in the
management frontend and then keeps an mTLS gRPC connection to the worker.

%install
install -Dm755 %{publish_dir}/paneo-device                    %{buildroot}/usr/bin/paneo-device
install -Dm644 %{source_dir}/packaging/config.yml             %{buildroot}/etc/paneo/config.yml
install -Dm644 %{source_dir}/packaging/debian/paneo-device.service %{buildroot}/usr/lib/systemd/system/paneo-device.service
install -Dm644 %{source_dir}/packaging/paneo-player.desktop   %{buildroot}/usr/share/paneo-device/paneo-player.desktop
install -Dm644 %{source_dir}/README.md                        %{buildroot}/usr/share/doc/paneo-device/README.md

%files
/usr/bin/paneo-device
%config(noreplace) /etc/paneo/config.yml
/usr/lib/systemd/system/paneo-device.service
/usr/share/paneo-device/paneo-player.desktop
/usr/share/doc/paneo-device/README.md

%post
systemctl daemon-reload >/dev/null 2>&1 || :
systemctl enable paneo-device.service >/dev/null 2>&1 || :
# Start on install, restart after an upgrade.
systemctl restart paneo-device.service >/dev/null 2>&1 || :

%preun
if [ "$1" -eq 0 ]; then
    systemctl disable --now paneo-device.service >/dev/null 2>&1 || :
fi

%postun
systemctl daemon-reload >/dev/null 2>&1 || :

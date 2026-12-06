# Titanium.Quic.UdpOffload

Socket batching for Titanium.Quic. This project is the only place that calls `sendmmsg` and `recvmmsg`. Equal-sized datagrams can carry a segmentation control message on that send, and a socket that asks for UDP_GRO reads a run of datagrams as one message that this project cuts at the size the kernel reports. Cryptography stays out. `TITANIUM_UDP_OFFLOAD=0` forces the portable socket path. The batch calls are used only after a loopback probe accepts them.

This package is experimental. It is not a FIPS-validated module. Cryptography stays in Titanium.Quic.

use strict;
use warnings;
use utf8;

sub on_message {
    my ($event) = @_;
    # Called when a text fragment arrives from the MUD server.
}

# Return true to consume an input command. Use mud_send() to send replacements.
sub on_input {
    my ($event) = @_;
    if ($event->{text} =~ /^g$/i) {
        mud_send($event->{session}, "get all");
        return 1;
    }
    return 0;
}

sub on_connected {
    my ($event) = @_;
    mud_log("Connected to session " . $event->{session});
}

sub on_disconnected { }
sub on_gmcp { }
sub on_command { }
sub on_timer { }

# Regex aliases are applied before on_input. Capture groups use $1, $2, etc.
# mud_alias('^l$', 'look');
# mud_alias('^k (.+)$', 'kill $1');
# mud_timer(15, $event->{session}, 'heartbeat');
1;

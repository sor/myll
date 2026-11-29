#include "dependent_forms.hpp"
std::uint64_t sizeOfBuiltin()
{
    return sizeof( int );
}
std::uint64_t sizeOfClass()
{
    return sizeof( Wrap );
}
int main()
{
    if( sizeof( int ) != 4 ) {
        return 1;
    }
    if( sizeof( "abc" ) != 4 ) {
        return 2;
    }
    if( sizeOfBuiltin() != 4 ) {
        return 3;
    }
    if( sizeOfClass() < 2 ) {
        return 4;
    }
    if( sizeOfParam<int>() != 4 ) {
        return 5;
    }
    if( sizeOfQualified<int>() != 4 ) {
        return 6;
    }
    if( countPack<int, int, int>( 1, 2, 3 ) != 3 ) {
        return 7;
    }
    if( countPack<int>( 5 ) != 1 ) {
        return 8;
    }
    if( dependentCatch<Host>() != 7 ) {
        return 9;
    }
    Fixed<Provider, 4> nt{};
    if( nt.values[0].marker != 3 ) {
        return 10;
    }
    return 0;
}

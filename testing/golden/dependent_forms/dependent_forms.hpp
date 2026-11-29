#pragma once
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <initializer_list>
#include <memory>
#include <string>
#include <type_traits>
#include <utility>
class Wrap;
template <typename K>
class Outer;
class Host;
class Provider;
template <typename K, typename K::Size n>
class Fixed;
class Wrap
{
public:
    int v{};
};
template <typename K>
class Outer
{
public:
    class Inner;
    class Inner
    {
    public:
        int n{};
    };
};
class Host
{
public:
    class Error;
    class Error
    {
    public:
        int code = 7;
    };
};
class Provider
{
public:
    using Size = std::int32_t;
    int marker = 3;
};
template <typename K, typename K::Size n>
class Fixed
{
public:
    K values[n]{};
};
std::uint64_t sizeOfBuiltin();
std::uint64_t sizeOfClass();
template <typename T>
inline std::uint64_t sizeOfParam();
template <typename T>
inline std::uint64_t sizeOfQualified();
template <typename... T>
inline std::uint64_t countPack(T... args);
template <typename T>
inline int dependentCatch();
template <typename T>
inline std::uint64_t sizeOfParam()
{
    return sizeof( T );
}
template <typename T>
inline std::uint64_t sizeOfQualified()
{
    return sizeof( typename Outer<T>::Inner );
}
template <typename... T>
inline std::uint64_t countPack(T... args)
{
    return sizeof...( T );
}
template <typename T>
inline int dependentCatch()
{
    try
    {
        throw Host::Error();
    }
    catch( typename T::Error e )
    {
        return e.code;
    }
    return 0;
}
